using System.Formats.Tar;
using System.Net;
using System.Text;
using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;
using Eaves.Core.Models;
using Xunit;

namespace Eaves.Tests;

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

        string tempModelsDir = Path.Combine(Path.GetTempPath(), $"eaves-models-test-{Guid.NewGuid():N}");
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
            Assert.Contains("/", m.HuggingFaceRepoId);
            Assert.StartsWith("https://huggingface.co/", m.HuggingFaceUrl);
        });
    }

    [Fact]
    public void TryDetectCustomModelDetectsParakeetNemotronMoonshineAndWhisperFolders()
    {
        string root = Path.Combine(Path.GetTempPath(), $"eaves-detect-{Guid.NewGuid():N}");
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

            string unifiedDir = Path.Combine(root, "sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-streaming-1120ms");
            Directory.CreateDirectory(unifiedDir);
            File.WriteAllText(Path.Combine(unifiedDir, "tokens.txt"), "<blk> 0\n");
            File.WriteAllText(Path.Combine(unifiedDir, "encoder.int8.onnx"), "x");
            File.WriteAllText(Path.Combine(unifiedDir, "decoder.int8.onnx"), "x");
            File.WriteAllText(Path.Combine(unifiedDir, "joiner.int8.onnx"), "x");

            var pu = ModelManager.TryDetectCustomModel(unifiedDir);
            Assert.NotNull(pu);
            Assert.Equal(AsrModelArchitecture.Transducer, pu!.Architecture);
            Assert.Equal(128, pu.FeatureDim);
            Assert.Equal("parakeet_unified", pu.ModelType);
            Assert.Equal(1120, pu.LookaheadMs);
            Assert.False(pu.SupportsLanguagePrompt);

            string nem35Dir = Path.Combine(root, "sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-560ms-int8-2026-06-11");
            Directory.CreateDirectory(nem35Dir);
            File.WriteAllText(Path.Combine(nem35Dir, "tokens.txt"), "<blk> 0\n");
            File.WriteAllText(Path.Combine(nem35Dir, "encoder.int8.onnx"), "x");
            File.WriteAllText(Path.Combine(nem35Dir, "decoder.int8.onnx"), "x");
            File.WriteAllText(Path.Combine(nem35Dir, "joiner.int8.onnx"), "x");

            var n35 = ModelManager.TryDetectCustomModel(nem35Dir);
            Assert.NotNull(n35);
            Assert.Equal(AsrModelArchitecture.Transducer, n35!.Architecture);
            Assert.Equal(128, n35.FeatureDim);
            Assert.Equal("nemotron", n35.ModelType);
            Assert.Equal(560, n35.LookaheadMs);
            Assert.True(n35.SupportsLanguagePrompt);
            Assert.False(n35.HasGpuWeights);

            // Adding FP16 GPU weights alongside INT8 should enable HasGpuWeights automatically
            File.WriteAllText(Path.Combine(nem35Dir, "encoder.fp16.onnx"), "x");
            File.WriteAllText(Path.Combine(nem35Dir, "decoder.onnx"), "x");
            File.WriteAllText(Path.Combine(nem35Dir, "joiner.onnx"), "x");

            var n35Gpu = ModelManager.TryDetectCustomModel(nem35Dir);
            Assert.NotNull(n35Gpu);
            Assert.True(n35Gpu!.HasGpuWeights);
            Assert.EndsWith("encoder.fp16.onnx", n35Gpu.GpuEncoderPath);
            Assert.EndsWith("decoder.onnx", n35Gpu.GpuDecoderPath);
            Assert.EndsWith("joiner.onnx", n35Gpu.GpuJoinerPath);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void StreamingLanguagesCatalogHasUniqueCodesAndResolvesAliases()
    {
        var langs = AsrModelCatalog.StreamingLanguages;
        Assert.True(langs.Count >= 28);
        Assert.Equal("auto", langs[0].Code);
        Assert.Equal(langs.Count, langs.Select(l => l.Code).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal("ja-JP", AsrModelCatalog.FindLanguageOrDefault("ja").Code);
        Assert.Equal("zh-CN", AsrModelCatalog.FindLanguageOrDefault("zh").Code);
        Assert.Equal("es", AsrModelCatalog.FindLanguageOrDefault("ES").Code);
        Assert.Equal("auto", AsrModelCatalog.FindLanguageOrDefault("nonexistent-lang").Code);
    }

    [Fact]
    public void ModelFamiliesGroupChunkVariantsCleanlyAndPreserveAllCatalogModels()
    {
        var families = AsrModelCatalog.Families;
        Assert.Equal(9, families.Count);
        Assert.Equal(AsrModelCatalog.All.Count, families.Sum(f => f.Variants.Count));

        var nemEn = families.Single(f => f.FamilyId == "nemotron-speech-en-0.6b");
        Assert.Equal(4, nemEn.Variants.Count);
        Assert.Equal([80, 160, 560, 1120], nemEn.Variants.Select(v => v.LookaheadMs).ToArray());
        Assert.Equal("nemotron-speech-0.6b-560ms-int8", nemEn.DefaultVariantId);
        Assert.False(nemEn.SupportsLanguagePrompt);

        var nem35 = families.Single(f => f.FamilyId == "nemotron-3.5-asr-0.6b");
        Assert.Equal(5, nem35.Variants.Count);
        Assert.Equal([80, 160, 320, 560, 1120], nem35.Variants.Select(v => v.LookaheadMs).ToArray());
        Assert.Equal("nemotron-3.5-asr-0.6b-560ms-int8", nem35.DefaultVariantId);
        Assert.True(nem35.SupportsLanguagePrompt);

        var pu = families.Single(f => f.FamilyId == "parakeet-unified-en-0.6b");
        Assert.Equal("parakeet-unified-en-0.6b", families[0].FamilyId);
        Assert.Equal(4, pu.Variants.Count);
        Assert.Equal([240, 560, 1120, 0], pu.Variants.Select(v => v.LookaheadMs).ToArray());
        Assert.Equal("Mode", pu.VariantSelectorLabel);
        Assert.Equal("parakeet-unified-en-0.6b-560ms-int8", pu.DefaultVariantId);
    }
}
