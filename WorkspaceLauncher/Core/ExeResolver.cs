using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WorkspaceLauncher.Core;

/// <summary>
/// 저장된 실행 파일 경로를 "지금 실행 가능한" 경로로 바꾼다.
/// 앱이 업데이트되면 경로가 바뀌는 경우가 많다.
///  - 버전 폴더: ...\Naver Whale\Application\5.39.412.57\whale.exe → ...\Application\whale.exe
///  - 스토어(MSIX) 앱: C:\Program Files\WindowsApps\MSTeams_26288..._x64__8wekyb3d8bbwe\ms-teams.exe
///    → %LocalAppData%\Microsoft\WindowsApps\MSTeams_8wekyb3d8bbwe\ms-teams.exe (실행 별칭, 버전 무관)
/// </summary>
public static class ExeResolver
{
    private static readonly Regex VersionDir = new(@"^\d+(\.\d+){1,3}$", RegexOptions.Compiled);

    private static string AliasRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps");

    /// <summary>캡처 시: 업데이트에도 유지되는 경로로 정규화 (현재 존재하는 경로만 사용)</summary>
    public static string Stabilize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        try
        {
            if (TryVersionLauncher(path, out var stable)) return stable;
            if (IsPackageInstallPath(path) && TryPackageAlias(path, out var alias)) return alias;
        }
        catch { /* 원래 경로 유지 */ }
        return path;
    }

    /// <summary>실행 시: 저장된 경로가 사라졌거나 직접 실행할 수 없으면 대체 경로를 찾는다</summary>
    public static string Resolve(string path)
    {
        path = Launcher.Expand(path);
        if (path.Length == 0 || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return path;
        try
        {
            if (TryVersionLauncher(path, out var stable)) return stable;
            bool packaged = IsPackageInstallPath(path);
            if (packaged && TryPackageAlias(path, out var alias)) return alias;
            if (!packaged && File.Exists(path)) return path;

            var exe = Path.GetFileName(path);
            if (TryNewestVersionSibling(path, out var sibling)) return sibling;
            if (TryRunningProcess(exe, out var running)) return running;
            if (TryAppPaths(exe, out var registered)) return registered;
            if (File.Exists(Path.Combine(AliasRoot, exe))) return Path.Combine(AliasRoot, exe);
        }
        catch { /* 원래 경로로 시도 */ }
        return path;
    }

    public static bool IsPackageInstallPath(string path) =>
        path.Contains(@"\Program Files\WindowsApps\", StringComparison.OrdinalIgnoreCase);

    /// <summary>...\Application\1.2.3.4\app.exe 이고 ...\Application\app.exe 가 있으면 그쪽(버전 무관 실행기)</summary>
    private static bool TryVersionLauncher(string path, out string result)
    {
        result = "";
        var dir = Path.GetDirectoryName(path);
        if (dir == null || !VersionDir.IsMatch(Path.GetFileName(dir))) return false;
        var parent = Path.GetDirectoryName(dir);
        if (parent == null) return false;
        var candidate = Path.Combine(parent, Path.GetFileName(path));
        if (!File.Exists(candidate)) return false;
        result = candidate;
        return true;
    }

    /// <summary>버전 폴더가 사라졌으면 같은 위치의 가장 높은 버전 폴더에서 같은 exe 를 찾는다</summary>
    private static bool TryNewestVersionSibling(string path, out string result)
    {
        result = "";
        var dir = Path.GetDirectoryName(path);
        if (dir == null || !VersionDir.IsMatch(Path.GetFileName(dir))) return false;
        var parent = Path.GetDirectoryName(dir);
        if (parent == null || !Directory.Exists(parent)) return false;
        var exe = Path.GetFileName(path);
        var best = Directory.GetDirectories(parent)
            .Where(d => VersionDir.IsMatch(Path.GetFileName(d)) && File.Exists(Path.Combine(d, exe)))
            .Select(d => (dir: d, ver: Version.TryParse(Path.GetFileName(d), out var v) ? v : new Version(0, 0)))
            .OrderByDescending(x => x.ver)
            .FirstOrDefault();
        if (best.dir == null) return false;
        result = Path.Combine(best.dir, exe);
        return true;
    }

    /// <summary>WindowsApps\&lt;Name&gt;_&lt;Ver&gt;_&lt;Arch&gt;__&lt;PublisherId&gt;\...\app.exe → 실행 별칭</summary>
    private static bool TryPackageAlias(string path, out string result)
    {
        result = "";
        const string marker = @"\WindowsApps\";
        int i = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return false;
        var rest = path[(i + marker.Length)..];
        int slash = rest.IndexOf('\\');
        if (slash <= 0) return false;
        var fullName = rest[..slash];
        int dbl = fullName.IndexOf("__", StringComparison.Ordinal);
        int first = fullName.IndexOf('_');
        if (dbl < 0 || first <= 0) return false;
        var family = fullName[..first] + "_" + fullName[(dbl + 2)..];
        var exe = Path.GetFileName(path);
        foreach (var candidate in new[] { Path.Combine(AliasRoot, family, exe), Path.Combine(AliasRoot, exe) })
        {
            if (File.Exists(candidate)) { result = candidate; return true; }
        }
        return false;
    }

    private static bool TryRunningProcess(string exe, out string result)
    {
        result = "";
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            using (p)
            {
                var path = WindowEnumerator.GetProcessPath((uint)p.Id);
                if (path.Length > 0 && File.Exists(path) && !IsPackageInstallPath(path))
                {
                    result = path;
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TryAppPaths(string exe, out string result)
    {
        result = "";
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = root.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{exe}");
            if (key?.GetValue(null) is string v)
            {
                v = Launcher.Expand(v);
                if (File.Exists(v)) { result = v; return true; }
            }
        }
        return false;
    }
}
