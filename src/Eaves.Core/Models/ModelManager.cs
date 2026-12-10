using System.Formats.Tar;
using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;
using Eaves.Core.Settings;

namespace Eaves.Core.Models;

public enum ModelDownloadPhase
{
    Downloading,
    Extracting,
    Completed
}

public readonly record struct ModelDownloadProgress(
    ModelDownloadPhase Phase,
    long BytesDownloaded,
    long TotalBytes,
    string StatusText)
{
    public double Fraction => TotalBytes > 0
        ? Math.Clamp((double)BytesDownloaded / TotalBytes, 0.0, 1.0)
        : 0.0;
}

public sealed class ModelManager
{
    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    private readonly string _modelsRootDirectory;
    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _vadDownloadLock = new(1, 1);

    public ModelManager(string? modelsRootDirectory = null, HttpClient? httpClient = null)
    {
        _modelsRootDirectory = modelsRootDirectory
            ?? Path.Combine(SettingsStore.GetDefaultAppDataDirectory(), "models");
        _httpClient = httpClient ?? SharedHttpClient;
    }

    public string ModelsRootDirectory => _modelsRootDirectory;

    public string GetSpeakerModelPath(SpeakerModelDescriptor? descriptor = null)
    {
        descriptor ??= SpeakerModelDescriptor.Default;
        return Path.Combine(_modelsRootDirectory, "speakers", descriptor.FileName);
    }

    public string? ResolveInstalledSpeakerModel(SpeakerModelDescriptor? descriptor = null)
    {
        string path = GetSpeakerModelPath(descriptor);
        return File.Exists(path) && new FileInfo(path).Length > 1024 * 1024 ? path : null;
    }

    public bool IsSpeakerModelInstalled(SpeakerModelDescriptor? descriptor = null) =>
        ResolveInstalledSpeakerModel(descriptor) is not null;

    public async Task<string> DownloadSpeakerModelAsync(
        SpeakerModelDescriptor? descriptor = null,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        descriptor ??= SpeakerModelDescriptor.Default;
        var existing = ResolveInstalledSpeakerModel(descriptor);
        if (existing is not null)
        {
            progress?.Report(new ModelDownloadProgress(ModelDownloadPhase.Completed, 1, 1, "Voice ID model ready"));
            return existing;
        }

        string targetPath = GetSpeakerModelPath(descriptor);
        string dir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(dir);

        string tempFile = targetPath + $".download-{Guid.NewGuid():N}";
        try
        {
            using var response = await GetWithRetryAsync(descriptor.DownloadUrl, cancellationToken);
            long totalBytes = response.Content.Headers.ContentLength ?? descriptor.ApproximateDownloadBytes;

            await using (var netStream = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var fileStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                var buffer = new byte[128 * 1024];
                long downloaded = 0;
                var lastReport = DateTime.UtcNow;

                progress?.Report(new ModelDownloadProgress(
                    ModelDownloadPhase.Downloading,
                    0,
                    totalBytes,
                    $"Downloading {descriptor.DisplayName}..."));

                while (true)
                {
                    int read = await netStream.ReadAsync(buffer, cancellationToken);
                    if (read == 0)
                        break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    downloaded += read;

                    var now = DateTime.UtcNow;
                    if ((now - lastReport).TotalMilliseconds >= 100 || downloaded == totalBytes)
                    {
                        lastReport = now;
                        double mbDone = downloaded / (1024.0 * 1024.0);
                        double mbTotal = totalBytes / (1024.0 * 1024.0);
                        progress?.Report(new ModelDownloadProgress(
                            ModelDownloadPhase.Downloading,
                            downloaded,
                            totalBytes,
                            $"Voice ID: {mbDone:F1} / {mbTotal:F1} MB"));
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempFile, targetPath, overwrite: true);

            progress?.Report(new ModelDownloadProgress(
                ModelDownloadPhase.Completed,
                1,
                1,
                "Voice ID model ready"));
            return targetPath;
        }
        finally
        {
            TryDeleteFile(tempFile);
        }
    }

    public string GetSileroVadPath() =>
        Path.Combine(_modelsRootDirectory, "vad", AsrModelCatalog.SileroVadFileName);

    public string? ResolveInstalledSileroVad()
    {
        string path = GetSileroVadPath();
        return File.Exists(path) && new FileInfo(path).Length > 100_000 ? path : null;
    }

    public async Task<string> EnsureSileroVadAsync(CancellationToken cancellationToken = default)
    {
        var existing = ResolveInstalledSileroVad();
        if (existing is not null)
            return existing;

        await _vadDownloadLock.WaitAsync(cancellationToken);
        try
        {
            existing = ResolveInstalledSileroVad();
            if (existing is not null)
                return existing;

            string targetPath = GetSileroVadPath();
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            string tempFile = targetPath + $".download-{Guid.NewGuid():N}";
            try
            {
                using var response = await GetWithRetryAsync(AsrModelCatalog.SileroVadDownloadUrl, cancellationToken);
                await using (var netStream = await response.Content.ReadAsStreamAsync(cancellationToken))
                await using (var fileStream = File.Create(tempFile))
                {
                    await netStream.CopyToAsync(fileStream, cancellationToken);
                }

                if (new FileInfo(tempFile).Length <= 100_000)
                    throw new InvalidDataException("Downloaded silero_vad.onnx appears incomplete or corrupt.");

                File.Move(tempFile, targetPath, overwrite: true);
                return targetPath;
            }
            finally
            {
                TryDeleteFile(tempFile);
            }
        }
        finally
        {
            _vadDownloadLock.Release();
        }
    }

    public string GetModelDirectory(AsrModelDescriptor model) =>
        Path.Combine(_modelsRootDirectory, model.ArchiveFolderName);

    public AsrModelFiles? ResolveInstalledModel(AsrModelDescriptor model)
    {
        string dir = GetModelDirectory(model);
        if (!Directory.Exists(dir))
            return null;

        string? vadPath = model.Architecture.UsesOfflineVadEngine() ? ResolveInstalledSileroVad() : null;

        AsrModelFiles files = model.Architecture switch
        {
            AsrModelArchitecture.NemoCtc => new AsrModelFiles(
                DisplayName: model.DisplayName,
                Architecture: AsrModelArchitecture.NemoCtc,
                DirectoryPath: dir,
                TokensPath: Path.Combine(dir, model.TokensFile),
                HasNativePunctuationAndCasing: model.HasNativePunctuationAndCasing,
                FeatureDim: model.FeatureDim,
                CtcModelPath: Path.Combine(dir, model.CtcModelFile!),
                ModelType: model.ModelType,
                LookaheadMs: model.LookaheadMs),

            AsrModelArchitecture.Transducer or AsrModelArchitecture.OfflineNemoTransducer => BuildTransducerFiles(model, dir, vadPath),

            AsrModelArchitecture.OfflineMoonshine => new AsrModelFiles(
                DisplayName: model.DisplayName,
                Architecture: AsrModelArchitecture.OfflineMoonshine,
                DirectoryPath: dir,
                TokensPath: Path.Combine(dir, model.TokensFile),
                HasNativePunctuationAndCasing: model.HasNativePunctuationAndCasing,
                FeatureDim: model.FeatureDim,
                EncoderPath: Path.Combine(dir, model.EncoderFile!),
                MoonshinePreprocessorPath: Path.Combine(dir, model.MoonshinePreprocessorFile!),
                MoonshineUncachedDecoderPath: Path.Combine(dir, model.MoonshineUncachedDecoderFile!),
                MoonshineCachedDecoderPath: Path.Combine(dir, model.MoonshineCachedDecoderFile!),
                SileroVadPath: vadPath,
                ModelType: model.ModelType),

            AsrModelArchitecture.OfflineWhisper => new AsrModelFiles(
                DisplayName: model.DisplayName,
                Architecture: AsrModelArchitecture.OfflineWhisper,
                DirectoryPath: dir,
                TokensPath: Path.Combine(dir, model.TokensFile),
                HasNativePunctuationAndCasing: model.HasNativePunctuationAndCasing,
                FeatureDim: model.FeatureDim,
                EncoderPath: Path.Combine(dir, model.EncoderFile!),
                DecoderPath: Path.Combine(dir, model.DecoderFile!),
                SileroVadPath: vadPath,
                ModelType: model.ModelType),

            _ => throw new NotSupportedException($"Unsupported model architecture: {model.Architecture}")
        };

        return files.AllRequiredFilesExist() ? files : null;
    }

    private static AsrModelFiles BuildTransducerFiles(AsrModelDescriptor model, string dir, string? vadPath)
    {
        var (gpuEnc, gpuDec, gpuJoin) = FindGpuTransducerWeights(dir);
        return new AsrModelFiles(
            DisplayName: model.DisplayName,
            Architecture: model.Architecture,
            DirectoryPath: dir,
            TokensPath: Path.Combine(dir, model.TokensFile),
            HasNativePunctuationAndCasing: model.HasNativePunctuationAndCasing,
            FeatureDim: model.FeatureDim,
            EncoderPath: Path.Combine(dir, model.EncoderFile!),
            DecoderPath: Path.Combine(dir, model.DecoderFile!),
            JoinerPath: Path.Combine(dir, model.JoinerFile!),
            SileroVadPath: vadPath,
            ModelType: model.ModelType,
            LookaheadMs: model.LookaheadMs,
            SupportsLanguagePrompt: model.SupportsLanguagePrompt,
            GpuEncoderPath: gpuEnc,
            GpuDecoderPath: gpuDec,
            GpuJoinerPath: gpuJoin);
    }

    private static (string? Encoder, string? Decoder, string? Joiner) FindGpuTransducerWeights(string dir)
    {
        string fp16Enc = Path.Combine(dir, "encoder.fp16.onnx");
        if (!File.Exists(fp16Enc))
            return (null, null, null);

        string dec = File.Exists(Path.Combine(dir, "decoder.onnx"))
            ? Path.Combine(dir, "decoder.onnx")
            : Path.Combine(dir, "decoder.fp16.onnx");
        string joi = File.Exists(Path.Combine(dir, "joiner.onnx"))
            ? Path.Combine(dir, "joiner.onnx")
            : Path.Combine(dir, "joiner.fp16.onnx");

        return File.Exists(dec) && File.Exists(joi)
            ? (fp16Enc, dec, joi)
            : (null, null, null);
    }

    /// <summary>
    /// Auto-detects any Sherpa-ONNX online CTC or Transducer model directory supplied by the user.
    /// </summary>
    public static AsrModelFiles? TryDetectCustomModel(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return null;

        string? tokens = Path.Combine(directoryPath, "tokens.txt");
        if (!File.Exists(tokens))
        {
            tokens = Directory.GetFiles(directoryPath, "*tokens.txt", SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (tokens is null)
                return null;
        }

        string[] onnxFiles = Directory.GetFiles(directoryPath, "*.onnx", SearchOption.TopDirectoryOnly);
        if (onnxFiles.Length == 0)
            return null;

        static string? PickPreferred(IEnumerable<string> candidates)
        {
            var list = candidates.ToList();
            if (list.Count == 0) return null;
            return list.FirstOrDefault(f => f.EndsWith(".int8.onnx", StringComparison.OrdinalIgnoreCase))
                ?? list[0];
        }

        string folderName = Path.GetFileName(directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        bool isParakeet = folderName.Contains("parakeet", StringComparison.OrdinalIgnoreCase);
        bool isNemotron = folderName.Contains("nemotron", StringComparison.OrdinalIgnoreCase);
        bool isWhisper = folderName.Contains("whisper", StringComparison.OrdinalIgnoreCase);
        bool isMoonshine = folderName.Contains("moonshine", StringComparison.OrdinalIgnoreCase);

        // Moonshine offline architecture
        string? preprocess = PickPreferred(onnxFiles.Where(f => Path.GetFileName(f).StartsWith("preprocess", StringComparison.OrdinalIgnoreCase)));
        string? uncachedDec = PickPreferred(onnxFiles.Where(f => Path.GetFileName(f).Contains("uncached_decode", StringComparison.OrdinalIgnoreCase)));
        string? cachedDec = PickPreferred(onnxFiles.Where(f => Path.GetFileName(f).Contains("cached_decode", StringComparison.OrdinalIgnoreCase)));
        string? moonshineEnc = PickPreferred(onnxFiles.Where(f => Path.GetFileName(f).StartsWith("encode", StringComparison.OrdinalIgnoreCase)));
        if ((isMoonshine || (preprocess is not null && uncachedDec is not null && cachedDec is not null))
            && preprocess is not null && moonshineEnc is not null && uncachedDec is not null && cachedDec is not null)
        {
            return new AsrModelFiles(
                DisplayName: string.IsNullOrWhiteSpace(folderName) ? "Custom Moonshine" : folderName,
                Architecture: AsrModelArchitecture.OfflineMoonshine,
                DirectoryPath: directoryPath,
                TokensPath: tokens,
                HasNativePunctuationAndCasing: true,
                FeatureDim: 80,
                EncoderPath: moonshineEnc,
                MoonshinePreprocessorPath: preprocess,
                MoonshineUncachedDecoderPath: uncachedDec,
                MoonshineCachedDecoderPath: cachedDec);
        }

        string? encoder = PickPreferred(onnxFiles.Where(f => Path.GetFileName(f).Contains("encoder", StringComparison.OrdinalIgnoreCase)));
        string? decoder = PickPreferred(onnxFiles.Where(f => Path.GetFileName(f).Contains("decoder", StringComparison.OrdinalIgnoreCase)));
        string? joiner = PickPreferred(onnxFiles.Where(f => Path.GetFileName(f).Contains("joiner", StringComparison.OrdinalIgnoreCase)));

        if (encoder is not null && decoder is not null && joiner is not null)
        {
            bool isParakeetUnifiedStreaming = isParakeet
                && folderName.Contains("unified", StringComparison.OrdinalIgnoreCase)
                && folderName.Contains("streaming", StringComparison.OrdinalIgnoreCase)
                && !folderName.Contains("non-streaming", StringComparison.OrdinalIgnoreCase);
            bool isNemotronMultilingual = isNemotron
                && (folderName.Contains("3.5", StringComparison.OrdinalIgnoreCase)
                    || folderName.Contains("multilingual", StringComparison.OrdinalIgnoreCase));

            bool hasPunct = isParakeet || isNemotron || TokensContainPunctuation(tokens);
            int featDim = (isParakeet || isNemotron) ? 128 : 80;
            var arch = isParakeetUnifiedStreaming
                ? AsrModelArchitecture.Transducer
                : (isParakeet ? AsrModelArchitecture.OfflineNemoTransducer : AsrModelArchitecture.Transducer);
            string modelType = isParakeetUnifiedStreaming
                ? "parakeet_unified"
                : (isParakeet ? "nemo_transducer" : (isNemotron ? "nemotron" : ""));
            int lookahead = folderName.Contains("1120ms", StringComparison.OrdinalIgnoreCase) ? 1120
                : folderName.Contains("560ms", StringComparison.OrdinalIgnoreCase) ? 560
                : folderName.Contains("320ms", StringComparison.OrdinalIgnoreCase) ? 320
                : folderName.Contains("240ms", StringComparison.OrdinalIgnoreCase) ? 240
                : folderName.Contains("80ms", StringComparison.OrdinalIgnoreCase) ? 80
                : 160;
            var (gpuEnc, gpuDec, gpuJoin) = FindGpuTransducerWeights(directoryPath);
            return new AsrModelFiles(
                DisplayName: string.IsNullOrWhiteSpace(folderName) ? "Custom Transducer" : folderName,
                Architecture: arch,
                DirectoryPath: directoryPath,
                TokensPath: tokens,
                HasNativePunctuationAndCasing: hasPunct,
                FeatureDim: featDim,
                EncoderPath: encoder,
                DecoderPath: decoder,
                JoinerPath: joiner,
                ModelType: modelType,
                LookaheadMs: lookahead,
                SupportsLanguagePrompt: isNemotronMultilingual,
                GpuEncoderPath: gpuEnc,
                GpuDecoderPath: gpuDec,
                GpuJoinerPath: gpuJoin);
        }

        if (isWhisper && encoder is not null && decoder is not null)
        {
            return new AsrModelFiles(
                DisplayName: string.IsNullOrWhiteSpace(folderName) ? "Custom Whisper" : folderName,
                Architecture: AsrModelArchitecture.OfflineWhisper,
                DirectoryPath: directoryPath,
                TokensPath: tokens,
                HasNativePunctuationAndCasing: true,
                FeatureDim: 80,
                EncoderPath: encoder,
                DecoderPath: decoder);
        }

        string? ctcModel = PickPreferred(onnxFiles.Where(f => Path.GetFileName(f).StartsWith("model", StringComparison.OrdinalIgnoreCase)));
        if (ctcModel is not null)
        {
            bool hasPunct = TokensContainPunctuation(tokens);
            return new AsrModelFiles(
                DisplayName: string.IsNullOrWhiteSpace(folderName) ? "Custom NeMo CTC" : folderName,
                Architecture: AsrModelArchitecture.NemoCtc,
                DirectoryPath: directoryPath,
                TokensPath: tokens,
                HasNativePunctuationAndCasing: hasPunct,
                CtcModelPath: ctcModel);
        }

        return null;
    }

    public bool IsModelInstalled(AsrModelDescriptor model) => ResolveInstalledModel(model) is not null;

    public bool HasGpuWeightsInstalled(AsrModelDescriptor model) => ResolveInstalledModel(model)?.HasGpuWeights == true;

    public void DeleteModel(AsrModelDescriptor model)
    {
        string dir = GetModelDirectory(model);
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    public async Task<AsrModelFiles> DownloadAndInstallAsync(
        AsrModelDescriptor model,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var alreadyInstalled = ResolveInstalledModel(model);
        if (alreadyInstalled is not null)
        {
            if (model.Architecture.UsesOfflineVadEngine() && string.IsNullOrEmpty(alreadyInstalled.SileroVadPath))
            {
                string vad = await EnsureSileroVadAsync(cancellationToken);
                alreadyInstalled = alreadyInstalled with { SileroVadPath = vad };
            }
            progress?.Report(new ModelDownloadProgress(ModelDownloadPhase.Completed, 1, 1, "Model ready"));
            return alreadyInstalled;
        }

        Directory.CreateDirectory(_modelsRootDirectory);

        string tempArchive = Path.Combine(_modelsRootDirectory, $".download-{model.Id}-{Guid.NewGuid():N}.tar.bz2");
        string stagingDir = Path.Combine(_modelsRootDirectory, $".staging-{model.Id}-{Guid.NewGuid():N}");

        try
        {
            // 1. Stream download to temp archive (with automatic transient CDN retry)
            using (var response = await GetWithRetryAsync(model.DownloadUrl, cancellationToken))
            {
                long totalBytes = response.Content.Headers.ContentLength ?? model.ApproximateDownloadBytes;

                await using var netStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var fileStream = new FileStream(tempArchive, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);

                var buffer = new byte[128 * 1024];
                long downloaded = 0;
                var lastReport = DateTime.UtcNow;

                progress?.Report(new ModelDownloadProgress(
                    ModelDownloadPhase.Downloading,
                    0,
                    totalBytes,
                    $"Downloading {model.DisplayName}..."));

                while (true)
                {
                    int read = await netStream.ReadAsync(buffer, cancellationToken);
                    if (read == 0)
                        break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    downloaded += read;

                    var now = DateTime.UtcNow;
                    if ((now - lastReport).TotalMilliseconds >= 100 || downloaded == totalBytes)
                    {
                        lastReport = now;
                        double mbDone = downloaded / (1024.0 * 1024.0);
                        double mbTotal = totalBytes / (1024.0 * 1024.0);
                        progress?.Report(new ModelDownloadProgress(
                            ModelDownloadPhase.Downloading,
                            downloaded,
                            totalBytes,
                            $"Downloading {mbDone:F1} / {mbTotal:F1} MB"));
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            // 2. Extract .tar.bz2 into isolated staging folder
            progress?.Report(new ModelDownloadProgress(
                ModelDownloadPhase.Extracting,
                1,
                1,
                $"Extracting {model.DisplayName}..."));

            Directory.CreateDirectory(stagingDir);
            await ExtractTarBz2Async(tempArchive, stagingDir, cancellationToken);

            // Locate extracted model folder (either stagingDir/ArchiveFolderName or stagingDir itself)
            string extractedModelDir = Path.Combine(stagingDir, model.ArchiveFolderName);
            if (!Directory.Exists(extractedModelDir))
            {
                string[] subDirs = Directory.GetDirectories(stagingDir);
                extractedModelDir = subDirs.Length == 1 ? subDirs[0] : stagingDir;
            }

            // Validate extracted directory BEFORE replacing any existing installation
            if (!File.Exists(Path.Combine(extractedModelDir, model.TokensFile)))
                throw new InvalidDataException($"Extracted archive for '{model.DisplayName}' is missing '{model.TokensFile}'.");

            string finalDir = GetModelDirectory(model);
            if (Directory.Exists(finalDir))
                Directory.Delete(finalDir, recursive: true);

            Directory.Move(extractedModelDir, finalDir);

            if (model.Architecture.UsesOfflineVadEngine())
            {
                progress?.Report(new ModelDownloadProgress(ModelDownloadPhase.Extracting, 1, 1, "Fetching Silero VAD (630 KB)..."));
                await EnsureSileroVadAsync(cancellationToken);
            }

            var resolved = ResolveInstalledModel(model)
                ?? throw new InvalidOperationException($"Extracted archive for '{model.DisplayName}' did not contain the expected model files.");

            progress?.Report(new ModelDownloadProgress(
                ModelDownloadPhase.Completed,
                1,
                1,
                $"{model.DisplayName} ready"));

            return resolved;
        }
        finally
        {
            TryDeleteFile(tempArchive);
            TryDeleteDirectory(stagingDir);
        }
    }

    private static async Task ExtractTarBz2Async(string archivePath, string destinationDir, CancellationToken cancellationToken)
    {
        string fullDest = Path.GetFullPath(destinationDir);
        if (!fullDest.EndsWith(Path.DirectorySeparatorChar))
            fullDest += Path.DirectorySeparatorChar;

        await using var fileStream = File.OpenRead(archivePath);
        await using var bz2Stream = new BZip2Stream(fileStream, CompressionMode.Decompress, decompressConcatenated: false);
        await using var tarReader = new TarReader(bz2Stream, leaveOpen: false);

        while (await tarReader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(entry.Name))
                continue;

            string safeRelative = entry.Name.TrimStart('/', '\\').Replace('/', Path.DirectorySeparatorChar);
            string targetPath = Path.GetFullPath(Path.Combine(fullDest, safeRelative));

            // Zip-slip guard
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Refusing to extract tar entry outside target directory: {entry.Name}");

            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                string? parent = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                await entry.ExtractToFileAsync(targetPath, overwrite: true, cancellationToken);
            }
        }
    }

    private static bool TokensContainPunctuation(string tokensPath)
    {
        try
        {
            int checkedLines = 0;
            foreach (string line in File.ReadLines(tokensPath))
            {
                if (checkedLines++ > 256) break;
                string token = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                if (token is "." or "," or "?")
                    return true;
            }
        }
        catch
        {
            // Ignore heuristic errors
        }

        return false;
    }

    private async Task<HttpResponseMessage> GetWithRetryAsync(string url, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (response.IsSuccessStatusCode)
                    return response;

                int status = (int)response.StatusCode;
                if (attempt == 0 && (status >= 500 || status == 429))
                {
                    response.Dispose();
                    await Task.Delay(1200, cancellationToken);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                return response;
            }
            catch (HttpRequestException) when (attempt == 0 && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(1200, cancellationToken);
            }
        }

        var finalResponse = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        finalResponse.EnsureSuccessStatusCode();
        return finalResponse;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(30)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Eaves/1.0 (.NET 11)");
        return client;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
