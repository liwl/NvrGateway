using System.Reflection;
using System.Runtime.InteropServices;

namespace NvrGateway.Core;

/// <summary>
/// 把稳定的托管 P/Invoke 名称映射到 Windows DLL 或 Linux SO。
/// 原生 SDK 按仓库目录 sdk/{Brand}/{OperatingSystem}/{Architecture} 原样发布，
/// 优先从该目录加载；同时兼容扁平输出目录和标准 runtimes/{rid}/native 目录。
/// </summary>
internal static class NativeSdkLibraryResolver
{
    internal const string Hikvision = "__NvrGateway_Hikvision";
    internal const string Dahua = "__NvrGateway_Dahua";
    internal const string Uniview = "__NvrGateway_Uniview";

    private static readonly object Sync = new();
    private static bool _registered;

    /// <summary>为 Core 程序集注册一次原生库解析器。</summary>
    internal static void EnsureRegistered()
    {
        lock (Sync)
        {
            if (_registered)
            {
                return;
            }

            if (!Environment.Is64BitProcess)
            {
                throw new PlatformNotSupportedException("NVR vendor SDKs require a 64-bit process.");
            }

            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            {
                throw new PlatformNotSupportedException("NVR vendor SDKs support Windows x64 and Linux x64 only.");
            }

            NativeLibrary.SetDllImportResolver(
                typeof(NativeSdkLibraryResolver).Assembly,
                Resolve);
            _registered = true;
        }
    }

    private static IntPtr Resolve(
        string libraryName,
        Assembly assembly,
        DllImportSearchPath? searchPath)
    {
        if (!TryGetSpec(libraryName, out var brand, out var candidates))
        {
            return IntPtr.Zero;
        }

        foreach (var directory in GetSearchDirectories(brand))
        {
            if (!Directory.Exists(directory))
            {
                continue;
            }

            PreloadDependencies(directory, candidates);
            foreach (var candidate in candidates)
            {
                var fullPath = Path.Combine(directory, candidate);
                if (File.Exists(fullPath) && NativeLibrary.TryLoad(fullPath, out var handle))
                {
                    return handle;
                }
            }
        }

        // 最后允许系统的 DLL 搜索路径或 LD_LIBRARY_PATH 提供原生 SDK。
        foreach (var candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, assembly, searchPath, out var handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero;
    }

    private static IReadOnlyList<string> GetSearchDirectories(string brand)
    {
        var baseDirectory = AppContext.BaseDirectory;
        var operatingSystem = OperatingSystem.IsWindows() ? "Windows" : "Linux";
        var runtimeId = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";
        return new[]
        {
            // 发布目录标准位置：sdk/{Brand}/{OperatingSystem}/{Architecture}。
            Path.Combine(baseDirectory, "sdk", brand, operatingSystem, "x64"),
            // 兼容直接拷贝到程序根目录的扁平部署。
            baseDirectory,
            // 兼容 NuGet 原生资源约定。
            Path.Combine(baseDirectory, "runtimes", runtimeId, "native")
        };
    }

    /// <summary>
    /// 加载 SDK 目录内同级的其他原生库，让主库的隐式依赖（如 HCCore、OpenSSL）
    /// 绑定到随仓库发布的版本，而不是系统路径里恰好存在的同名库。
    /// </summary>
    private static void PreloadDependencies(string directory, IReadOnlyList<string> candidates)
    {
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            var fileName = Path.GetFileName(path);
            if (candidates.Contains(fileName, StringComparer.OrdinalIgnoreCase) || !IsNativeLibrary(fileName))
            {
                continue;
            }

            NativeLibrary.TryLoad(path, out _);
        }
    }

    private static bool IsNativeLibrary(string fileName)
        => OperatingSystem.IsWindows()
            ? fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            : fileName.EndsWith(".so", StringComparison.Ordinal) || fileName.Contains(".so.", StringComparison.Ordinal);

    private static bool TryGetSpec(
        string libraryName,
        out string brand,
        out IReadOnlyList<string> candidates)
    {
        var windows = OperatingSystem.IsWindows();

        if (libraryName == Hikvision)
        {
            brand = "Hikvision";
            candidates = windows ? new[] { "HCNetSDK.dll" } : new[] { "libhcnetsdk.so" };
            return true;
        }

        if (libraryName == Dahua)
        {
            brand = "Dahua";
            candidates = windows ? new[] { "dhnetsdk.dll" } : new[] { "libdhnetsdk.so" };
            return true;
        }

        if (libraryName == Uniview)
        {
            brand = "Uniview";
            candidates = windows
                ? new[] { "NetDEVSDK.dll" }
                : new[] { "libNetDEVSDK.so", "libnetdevsdk.so" };
            return true;
        }

        brand = string.Empty;
        candidates = Array.Empty<string>();
        return false;
    }
}
