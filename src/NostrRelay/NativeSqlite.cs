using System.Runtime.InteropServices;

namespace NostrRelay;

/// <summary>
/// The vendored sqlite-net code P/Invokes a native library named "sqlite3"
/// (see <c>SQLite3.LibraryPath</c>). Rather than ship a native binary or take a
/// NuGet dependency, redirect that import to the SQLite library the operating
/// system already provides: <c>winsqlite3.dll</c> on Windows, and the system
/// <c>libsqlite3</c> on Linux/macOS.
/// </summary>
public static class NativeSqlite
{
    private static bool _registered;
    private static readonly object Gate = new();

    private static readonly string[] Candidates = OperatingSystem.IsWindows()
        ? ["winsqlite3.dll", "sqlite3.dll", "sqlite3"]
        : OperatingSystem.IsMacOS()
            ? ["libsqlite3.0.dylib", "libsqlite3.dylib", "sqlite3"]
            : ["libsqlite3.so.0", "libsqlite3.so", "sqlite3"];

    /// <summary>Register the import resolver once for the vendored SQLite code.</summary>
    public static void EnsureRegistered()
    {
        lock (Gate)
        {
            if (_registered) return;
            NativeLibrary.SetDllImportResolver(typeof(NativeSqlite).Assembly, Resolve);
            _registered = true;
        }
    }

    private static IntPtr Resolve(string libraryName, System.Reflection.Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != "sqlite3")
            return IntPtr.Zero; // fall back to default resolution

        foreach (string candidate in Candidates)
            if (NativeLibrary.TryLoad(candidate, assembly, searchPath, out IntPtr handle))
                return handle;

        return IntPtr.Zero;
    }
}
