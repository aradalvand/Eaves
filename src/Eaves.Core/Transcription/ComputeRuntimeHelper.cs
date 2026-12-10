using Eaves.Core.Settings;

namespace Eaves.Core.Transcription;

/// <summary>
/// Discovers and configures local NVIDIA CUDA 12 + cuDNN 9 runtime libraries for Sherpa-ONNX
/// without requiring a system-wide CUDA Toolkit install or PATH modification.
/// </summary>
public static class ComputeRuntimeHelper
{
    private static readonly Lock InitLock = new();
    private static bool _pathRegistered;

    public static string GetCudaRuntimeDirectory() =>
        Path.Combine(SettingsStore.GetDefaultAppDataDirectory(), "cuda");

    public static string GetCudaConfigFilePath() =>
        Path.Combine(SettingsStore.GetDefaultAppDataDirectory(), "cuda-provider.config");

    /// <summary>
    /// Prepends %LOCALAPPDATA%\Eaves\cuda to the current process PATH so Windows LoadLibrary
    /// resolves cublas64_12.dll, cudart64_12.dll, and cudnn64_9.dll on demand without touching user/system PATH.
    /// </summary>
    public static void RegisterCudaDllSearchPath()
    {
        if (!OperatingSystem.IsWindows())
            return;

        lock (InitLock)
        {
            if (_pathRegistered)
                return;
            _pathRegistered = true;

            string cudaDir = GetCudaRuntimeDirectory();
            if (!Directory.Exists(cudaDir))
                return;

            string currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            if (!currentPath.Contains(cudaDir, StringComparison.OrdinalIgnoreCase))
            {
                Environment.SetEnvironmentVariable("PATH", $"{cudaDir};{currentPath}");
            }
        }
    }

    /// <summary>
    /// Returns true if Sherpa-ONNX's CUDA execution provider DLL and the required CUDA 12 / cuDNN 9
    /// runtime DLLs are available locally.
    /// </summary>
    public static bool IsCudaRuntimeAvailable()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        RegisterCudaDllSearchPath();

        string baseDir = AppContext.BaseDirectory;
        if (!File.Exists(Path.Combine(baseDir, "onnxruntime_providers_cuda.dll")))
            return false;

        return HasDll("cudart64_12.dll")
               && HasDll("cublas64_12.dll")
               && HasDll("cudnn64_9.dll");
    }

    /// <summary>
    /// Ensures an optimal ONNX Runtime CUDA provider config exists (kNextPowerOfTwo + HEURISTIC)
    /// and returns the Sherpa-ONNX provider string ("cuda:<configPath>").
    /// </summary>
    public static string GetCudaProviderString()
    {
        try
        {
            string dir = SettingsStore.GetDefaultAppDataDirectory();
            Directory.CreateDirectory(dir);
            string cfgPath = GetCudaConfigFilePath();

            // kNextPowerOfTwo prevents GPU memory-arena reallocation thrashing across dynamic streaming
            // window shapes (up to 6x faster on Parakeet Unified 1120ms and 15-20% faster on 560ms/240ms)
            // while staying well under 2 GB VRAM on 6 GB+ GPUs.
            const string content =
                "# Eaves ONNX Runtime CUDA Provider options (tuned for low-latency streaming on 6GB+ GPUs)\n" +
                "arena_extend_strategy=kNextPowerOfTwo\n" +
                "cudnn_conv_algo_search=HEURISTIC\n" +
                "do_copy_in_default_stream=1\n";

            if (!File.Exists(cfgPath) || !string.Equals(File.ReadAllText(cfgPath), content, StringComparison.Ordinal))
                File.WriteAllText(cfgPath, content);

            return $"cuda:{cfgPath}";
        }
        catch
        {
            return "cuda";
        }
    }

    private static bool HasDll(string dllName)
    {
        if (File.Exists(Path.Combine(GetCudaRuntimeDirectory(), dllName)))
            return true;

        if (File.Exists(Path.Combine(AppContext.BaseDirectory, dllName)))
            return true;

        string? cudaPath = Environment.GetEnvironmentVariable("CUDA_PATH");
        if (!string.IsNullOrWhiteSpace(cudaPath) && File.Exists(Path.Combine(cudaPath, "bin", dllName)))
            return true;

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    if (File.Exists(Path.Combine(segment, dllName)))
                        return true;
                }
                catch
                {
                    // Ignore malformed PATH entries
                }
            }
        }

        return false;
    }
}
