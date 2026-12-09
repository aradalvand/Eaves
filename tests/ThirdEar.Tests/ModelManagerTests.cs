using System.Formats.Tar;
using System.Net;
using System.Text;
using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;
using ThirdEar.Core.Models;
using Xunit;

namespace ThirdEar.Tests;

public sealed class ModelManagerTests
{
    private sealed class InMemoryArchiveHttpHandler(byte[] archiveBytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(archiveBytes);
            content.Headers.ContentLength = archiveBytes.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private static byte[] CreateSyntheticTarBz2(string rootFolder, params (string FileName, string Content)[] files)
    {
        using var tarStream = new MemoryStream();
        using (var tarWriter = new TarWriter(tarStream, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (fileName, content) in files)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, $"{rootFolder}/{fileName}")
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content))
                };
                tarWriter.WriteEntry(entry);
            }
        }

        tarStream.Position = 0;
        using var bz2Out = new MemoryStream();
        using (var bz2 = new BZip2Stream(bz2Out, CompressionMode.Compress, decompressConcatenated: false))
        {
            tarStream.CopyTo(bz2);
        }

        return bz2Out.ToArray();
    }

    [Fact]
    public async Task DownloadsExtractsValidatesAndDeletesTarBz2ModelArchive()
    {
        var kroko = AsrModelCatalog.FindOrDefault("kroko-zipformer-en");
        byte[] archiveBytes = CreateSyntheticTarBz2(
            kroko.ArchiveFolderName,
            ("encoder.onnx", "fake-encoder-bytes"),
            ("decoder.onnx", "fake-decoder-bytes"),
            ("joiner.onnx", "fake-joiner-bytes"),
            ("tokens.txt", "<blk> 0\n. 1\n"));

        string tempModelsDir = Path.Combine(Path.GetTempPath(), $"thirdear-models-test-{Guid.NewGuid():N}");
        try
        {
            using var httpClient = new HttpClient(new InMemoryArchiveHttpHandler(archiveBytes));
            var manager = new ModelManager(tempModelsDir, httpClient);

            Assert.False(manager.IsModelInstalled(kroko));

            var phases = new List<ModelDownloadPhase>();
            var progress = new Progress<ModelDownloadProgress>(p =>
            {
                lock (phases) phases.Add(p.Phase);
            });

            var files = await manager.DownloadAndInstallAsync(kroko, progress);

            Assert.True(files.AllRequiredFilesExist());
            Assert.True(manager.IsModelInstalled(kroko));
            Assert.Equal(AsrModelArchitecture.Transducer, files.Architecture);

            var detected = ModelManager.TryDetectCustomModel(files.DirectoryPath);
            Assert.NotNull(detected);
            Assert.True(detected!.HasNativePunctuationAndCasing);

            manager.DeleteModel(kroko);
            Assert.False(manager.IsModelInstalled(kroko));
        }
        finally
        {
            if (Directory.Exists(tempModelsDir))
                Directory.Delete(tempModelsDir, recursive: true);
        }
    }

    [Fact]
    public void CatalogEntriesHaveValidUrlsAndUniqueIds()
    {
        var all = AsrModelCatalog.All;
        Assert.NotEmpty(all);
        Assert.Equal(all.Count, all.Select(m => m.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(all, m =>
        {
            Assert.StartsWith("https://", m.DownloadUrl);
            Assert.EndsWith(".tar.bz2", m.DownloadUrl);
            Assert.True(m.ApproximateDownloadBytes > 0);
        });
    }

    [Fact]
    public void TryDetectCustomModelDetectsParakeetNemotronMoonshineAndWhisperFolders()
    {
        string root = Path.Combine(Path.GetTempPath(), $"thirdear-detect-{Guid.NewGuid():N}");
        try
        {
            string parakeetDir = Path.Combine(root, "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8");
            Directory.CreateDirectory(parakeetDir);
            File.WriteAllText(Path.Combine(parakeetDir, "tokens.txt"), "<blk> 0\n");
            File.WriteAllText(Path.Combine(parakeetDir, "encoder.int8.onnx"), "x");
            File.WriteAllText(Path.Combine(parakeetDir, "decoder.int8.onnx"), "x");
            File.WriteAllText(Path.Combine(parakeetDir, "joiner.int8.onnx"), "x");

            var p = ModelManager.TryDetectCustomModel(parakeetDir);
            Assert.NotNull(p);
            Assert.Equal(AsrModelArchitecture.OfflineNemoTransducer, p!.Architecture);
            Assert.Equal(128, p.FeatureDim);
            Assert.Equal("nemo_transducer", p.ModelType);

            string nemotronDir = Path.Combine(root, "sherpa-onnx-nemotron-speech-0.6b-560ms");
            Directory.CreateDirectory(nemotronDir);
            File.WriteAllText(Path.Combine(nemotronDir, "tokens.txt"), "<blk> 0\n");
            File.WriteAllText(Path.Combine(nemotronDir, "encoder.int8.onnx"), "x");
            File.WriteAllText(Path.Combine(nemotronDir, "decoder.int8.onnx"), "x");
            File.WriteAllText(Path.Combine(nemotronDir, "joiner.int8.onnx"), "x");

            var n = ModelManager.TryDetectCustomModel(nemotronDir);
            Assert.NotNull(n);
            Assert.Equal(AsrModelArchitecture.Transducer, n!.Architecture);
            Assert.Equal(128, n.FeatureDim);
            Assert.Equal("nemotron", n.ModelType);

            string whisperDir = Path.Combine(root, "sherpa-onnx-whisper-distil-small.en");
            Directory.CreateDirectory(whisperDir);
            File.WriteAllText(Path.Combine(whisperDir, "distil-small.en-tokens.txt"), "a 0\n");
            File.WriteAllText(Path.Combine(whisperDir, "distil-small.en-encoder.int8.onnx"), "x");
            File.WriteAllText(Path.Combine(whisperDir, "distil-small.en-decoder.int8.onnx"), "x");

            var w = ModelManager.TryDetectCustomModel(whisperDir);
            Assert.NotNull(w);
            Assert.Equal(AsrModelArchitecture.OfflineWhisper, w!.Architecture);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
