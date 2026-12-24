using System.Reflection;
using System.Runtime.InteropServices;

namespace NvrGateway.Core;

/// <summary>
/// 把稳定的托管 P/Invoke 名称映射到 Windows DLL 或 Linux SO。
/// 厂商 SDK 可以位于程序根目录，也可以放在标准 runtimes/{rid}/native 目录。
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
        var candidates = GetCandidates(libraryName);
        if (candidates.Count == 0)
        {
            return IntPtr.Zero;
        }

        var runtimeId = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";
        var searchDirectories = new[]
        {
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "runtimes", runtimeId, "native")
        };

        foreach (var directory in searchDirectories)
        {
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

    private static IReadOnlyList<string> GetCandidates(string libraryName)
    {
        if (libraryName == Hikvision)
        {
            return OperatingSystem.IsWindows()
                ? new[] { "HCNetSDK.dll" }
                : new[] { "libhcnetsdk.so" };
        }

        if (libraryName == Dahua)
        {
            return OperatingSystem.IsWindows()
                ? new[] { "dhnetsdk.dll" }
                : new[] { "libdhnetsdk.so" };
        }

        if (libraryName == Uniview)
        {
            return OperatingSystem.IsWindows()
                ? new[] { "NetDEVSDK.dll" }
                : new[] { "libNetDEVSDK.so", "libnetdevsdk.so" };
        }

        return Array.Empty<string>();
    }
}
