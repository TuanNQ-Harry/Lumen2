using Whisper.net;
using Whisper.net.LibraryLoader;

namespace Lumen2.Translation;

/// <summary>
/// Configures <see cref="RuntimeOptions.RuntimeLibraryOrder"/> before factory initialization
/// and handles clean fallback from Vulkan GPU execution to CPU when Vulkan is unavailable.
/// </summary>
public static class WhisperRuntimeConfigurator
{
    private static readonly object RuntimeInitLock = new();

    /// <summary>
    /// Configures Whisper.net 1.9.1 runtime probing order prior to factory creation.
    /// </summary>
    /// <remarks>
    /// Verified against Whisper.net 1.9.1: <see cref="RuntimeOptions"/> exposes
    /// <see cref="RuntimeOptions.RuntimeLibraryOrder"/>, <see cref="RuntimeOptions.LibraryPath"/>,
    /// and <see cref="RuntimeOptions.LoadedLibrary"/>.
    /// </remarks>
    public static void ConfigureRuntimeOrder(bool useVulkan)
    {
        lock (RuntimeInitLock)
        {
            RuntimeOptions.RuntimeLibraryOrder = useVulkan
                ? [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu]
                : [RuntimeLibrary.Cpu];
        }
    }

    /// <summary>
    /// Resolves the active backend reported by <see cref="RuntimeOptions.LoadedLibrary"/> and GPU toggle.
    /// </summary>
    public static WhisperActiveRuntime ResolveActiveRuntime(bool useGpuRequested)
    {
        if (!useGpuRequested)
        {
            return WhisperActiveRuntime.Cpu;
        }

        return RuntimeOptions.LoadedLibrary switch
        {
            RuntimeLibrary.Vulkan => WhisperActiveRuntime.Vulkan,
            RuntimeLibrary.Cpu or RuntimeLibrary.CpuNoAvx => WhisperActiveRuntime.Cpu,
            null => WhisperActiveRuntime.Unknown,
            _ => WhisperActiveRuntime.Cpu
        };
    }

    /// <summary>
    /// Executes an initialization action preferring Vulkan when <paramref name="useVulkan"/> is enabled
    /// and automatically falling back to CPU (<c>UseGpu = false</c>) if Vulkan loading or GPU init fails.
    /// </summary>
    public static (TResult Result, WhisperActiveRuntime ActiveRuntime, bool FellBackToCpu) InitializeWithFallback<TResult>(
        bool useVulkan,
        Func<bool, TResult> createAction,
        Action<string>? log = null)
    {
        (TResult result, WhisperActiveRuntime active, bool fellBack, _) =
            InitializeWithFallbackCore(useVulkan, createAction, log);
        return (result, active, fellBack);
    }

    /// <summary>
    /// Executes a model-scoped initialization action preferring Vulkan when <paramref name="preferVulkan"/> is enabled,
    /// automatically falling back to CPU (<c>preferVulkan = false</c>) and returning any Vulkan failure exception.
    /// </summary>
    internal static (T Result, WhisperActiveRuntime ActiveRuntime, bool FellBackToCpu, Exception? FallbackException) InitializeWithFallback<T>(
        string modelPath,
        bool preferVulkan,
        Func<bool, T> factoryCreate,
        Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        return InitializeWithFallbackCore(preferVulkan, factoryCreate, log);
    }

    /// <summary>
    /// Creates a <see cref="WhisperFactory"/> preferring Vulkan when enabled and falling back to CPU on failure.
    /// </summary>
    public static (WhisperFactory Factory, WhisperActiveRuntime ActiveRuntime, bool FellBackToCpu) CreateFactoryWithFallback(
        string modelPath,
        bool useVulkan,
        Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        if (!File.Exists(modelPath))
        {
            throw new FileNotFoundException("Whisper GGML model file not found.", modelPath);
        }

        (WhisperFactory factory, WhisperActiveRuntime activeRuntime, bool fellBackToCpu, _) = InitializeWithFallback(
            modelPath,
            useVulkan,
            useGpu => WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = useGpu }),
            log);

        return (factory, activeRuntime, fellBackToCpu);
    }

    private static (T Result, WhisperActiveRuntime ActiveRuntime, bool FellBackToCpu, Exception? FallbackException) InitializeWithFallbackCore<T>(
        bool preferVulkan,
        Func<bool, T> factoryCreate,
        Action<string>? log)
    {
        ArgumentNullException.ThrowIfNull(factoryCreate);

        lock (RuntimeInitLock)
        {
            ConfigureRuntimeOrder(preferVulkan);

            if (!preferVulkan)
            {
                T cpuResult = factoryCreate(false);
                return (cpuResult, WhisperActiveRuntime.Cpu, false, null);
            }

            try
            {
                T gpuResult = factoryCreate(true);
                WhisperActiveRuntime active = ResolveActiveRuntime(useGpuRequested: true);
                if (active == WhisperActiveRuntime.Unknown)
                {
                    active = WhisperActiveRuntime.Cpu;
                }

                return (gpuResult, active, active != WhisperActiveRuntime.Vulkan, null);
            }
            catch (Exception ex)
            {
                log?.Invoke($"Whisper Vulkan initialization failed ({ex.GetType().Name}: {ex.Message}); falling back to CPU.");

                if (RuntimeOptions.LoadedLibrary is null)
                {
                    RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cpu];
                }

                T fallbackResult = factoryCreate(false);
                return (fallbackResult, WhisperActiveRuntime.Cpu, true, ex);
            }
        }
    }
}
