using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WorkspaceLauncher.Core;

public sealed class RestoreReport
{
    public int Reused { get; set; }
    public int Launched { get; set; }
    public int Placed => Placements.Count;

    /// <summary>항목 → 배치한 창. 시작 시 재정렬 패스가 같은 창을 계속 추적하는 데 쓴다</summary>
    public Dictionary<LayoutItem, IntPtr> Placements { get; } = new();

    /// <summary>항목별 문제 (나중에 창을 찾으면 지워진다)</summary>
    public Dictionary<LayoutItem, string> Issues { get; } = new();

    public IReadOnlyList<string> Problems => Issues.Values.ToList();

    public string Summary =>
        $"배치 {Placed}개 (기존 창 {Reused} · 새로 실행 {Launched})" +
        (Issues.Count > 0 ? $" · 문제 {Issues.Count}건" : "");
}

/// <summary>
/// 프로필 복원 엔진.
/// 1) 이미 떠 있는 창을 찾아 중복 실행 없이 재배치
/// 2) 없는 항목만 실행 (막 시작된 프로세스가 있으면 그 창이 뜰 때까지 잠시 기다림 — 시작 프로그램과 중복 실행 방지)
/// 3) 새 창(HWND)이 나타날 때까지 폴링하며 기다렸다가 배치
/// 4) 앱이 스스로 위치를 되돌리는 경우를 대비해 잠시 후 다시 맞춤
/// UI 스레드(STA)에서 호출한다 — 탐색기 COM 자동화 때문.
/// </summary>
public sealed class LayoutRestorer
{
    public int LaunchTimeoutSec { get; init; } = 20;

    /// <summary>이 시간 안에 시작된 같은 프로그램이 있으면 바로 실행하지 않고 창이 뜨기를 기다린다</summary>
    public int RecentStartWindowSec { get; init; } = 90;

    /// <summary>막 시작된 프로그램의 창을 기다리는 최대 시간 — 지나면 직접 실행</summary>
    public int StartingGraceSec { get; init; } = 15;

    private const int PollMs = 150;

    public async Task<RestoreReport> ApplyAsync(Profile profile, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var report = new RestoreReport();
        var monitors = MonitorService.GetMonitors();
        var items = profile.Items.Where(i => i.Enabled).ToList();
        ApplyLog.Write($"적용 시작 '{profile.Name}' — 항목 {items.Count}개, {MonitorService.GetSummary(monitors)} [{MonitorService.GetSignature(monitors)}]" +
                       (string.IsNullOrEmpty(profile.MonitorSignature) || profile.MonitorSignature == MonitorService.GetSignature(monitors)
                           ? "" : $" ※ 저장 당시 모니터 구성과 다름 [{profile.MonitorSignature}]"));
        if (items.Count == 0) return report;

        var claimed = new HashSet<IntPtr>();
        var placed = report.Placements;
        var launched = new HashSet<LayoutItem>();
        var settle = new HashSet<LayoutItem>();   // 배치 후 재보정 대상
        var pids = new Dictionary<LayoutItem, int>();
        var noFresh = new HashSet<IntPtr>();

        // ---- 1단계: 이미 떠 있는 창 재사용 ----
        var windows = WindowEnumerator.GetTopLevelWindows();
        var paths = ExplorerPathsIfNeeded(items);
        foreach (var (item, w) in Assign(items, windows, claimed, paths, pids, noFresh))
        {
            progress?.Report($"재배치: {item.Name}");
            PlaceItem(item, w.Handle, monitors);
            placed[item] = w.Handle;
            report.Reused++;
            ApplyLog.Write($"  재사용 {item.Name} ← {Describe(w)}");
        }

        // ---- 2단계: 없는 항목 실행 ----
        var before = new HashSet<IntPtr>(windows.Select(w => w.Handle));
        var pending = new List<LayoutItem>();
        var deferred = new List<LayoutItem>();   // 프로그램이 막 시작되는 중 → 창을 먼저 기다림
        foreach (var item in items.Where(i => !placed.ContainsKey(i)))
        {
            if (!item.LaunchIfMissing || !Launcher.CanLaunch(item))
            {
                // 시작 프로그램이 아직 뜨는 중일 수 있으므로 기다려 본다
                if (IsStarting(item)) { deferred.Add(item); continue; }
                Fail(report, item, "열린 창이 없어 건너뜀 (실행 안 함 항목)");
                continue;
            }
            if (IsStarting(item))
            {
                ApplyLog.Write($"  대기 {item.Name} — {EffectiveProcessName(item)} 이(가) 막 시작됨, 창이 뜨기를 기다림");
                deferred.Add(item);
                continue;
            }
            if (await TryLaunch(item, report, pids, progress, ct))
            {
                launched.Add(item);
                pending.Add(item);
            }
        }

        // ---- 3단계: 새 창이 뜰 때까지 폴링 ----
        var sw = Stopwatch.StartNew();
        int limitSec = LaunchTimeoutSec + (deferred.Count > 0 ? StartingGraceSec : 0);
        while ((pending.Count > 0 || deferred.Count > 0) && sw.Elapsed.TotalSeconds < limitSec)
        {
            await Task.Delay(PollMs, ct);
            var current = WindowEnumerator.GetTopLevelWindows();
            var fresh = new HashSet<IntPtr>(current.Where(w => !before.Contains(w.Handle)).Select(w => w.Handle));

            // 막 시작된 프로그램: 기존 창도 후보 (엑셀은 로딩 중 제목이 "Excel" 이었다가 파일명으로 바뀐다)
            if (deferred.Count > 0)
            {
                var dp = ExplorerPathsIfNeeded(deferred);
                foreach (var (item, w) in Assign(deferred, current, claimed, dp, pids, fresh))
                {
                    progress?.Report($"배치: {item.Name}");
                    PlaceItem(item, w.Handle, monitors);
                    placed[item] = w.Handle;
                    deferred.Remove(item);
                    settle.Add(item);
                    report.Reused++;
                    ApplyLog.Write($"  시작 중이던 창 배치 {item.Name} ← {Describe(w)} ({sw.Elapsed.TotalSeconds:0.0}초)");
                }
                if (sw.Elapsed.TotalSeconds >= StartingGraceSec)
                {
                    foreach (var item in deferred.ToList())
                    {
                        deferred.Remove(item);
                        if (!item.LaunchIfMissing || !Launcher.CanLaunch(item))
                        {
                            Fail(report, item, "열린 창이 없어 건너뜀 (실행 안 함 항목)");
                            continue;
                        }
                        if (await TryLaunch(item, report, pids, progress, ct))
                        {
                            launched.Add(item);
                            pending.Add(item);
                        }
                    }
                }
            }

            if (pending.Count == 0) continue;
            bool folderPending = pending.Any(i => i.Kind == TargetKind.Folder);
            if (fresh.Count == 0 && !folderPending) continue;

            // 탐색기는 Win11 탭 모드에서 기존 창에 탭으로 열릴 수 있어 기존 탐색기 창도 후보에 포함
            var candidates = current.Where(w => fresh.Contains(w.Handle) ||
                                                (folderPending && LayoutCapture.IsExplorerWindow(w))).ToList();
            var p = folderPending ? WindowEnumerator.GetExplorerFolderPaths() : Empty;
            foreach (var (item, w) in Assign(pending, candidates, claimed, p, pids, fresh))
            {
                progress?.Report($"배치: {item.Name}");
                PlaceItem(item, w.Handle, monitors);
                placed[item] = w.Handle;
                pending.Remove(item);
                settle.Add(item);
                ApplyLog.Write($"  새 창 배치 {item.Name} ← {Describe(w)} ({sw.Elapsed.TotalSeconds:0.0}초)");
            }
        }
        foreach (var item in pending.Concat(deferred))
            Fail(report, item, $"{limitSec}초 안에 창을 찾지 못함");

        // ---- 4단계: 안정화 — 앱이 자기 위치를 복원하거나 스플래시가 교체된 경우 재보정 ----
        if (settle.Count > 0)
        {
            for (int round = 0; round < 3; round++)
            {
                await Task.Delay(round == 0 ? 600 : 900, ct);
                var current = WindowEnumerator.GetTopLevelWindows();
                foreach (var item in settle.Where(placed.ContainsKey).ToList())
                {
                    var h = placed[item];
                    if (WindowMover.IsAlive(h))
                    {
                        if (IsDrifted(item, h, monitors)) PlaceItem(item, h, monitors);
                        continue;
                    }
                    // 스플래시 창이 닫히고 메인 창이 새로 뜬 경우
                    claimed.Remove(h);
                    var fresh = new HashSet<IntPtr>(current.Where(w => !before.Contains(w.Handle)).Select(w => w.Handle));
                    var match = Assign(new[] { item }, current.Where(w => fresh.Contains(w.Handle)), claimed, Empty, pids, fresh).FirstOrDefault();
                    if (match.w != null)
                    {
                        PlaceItem(item, match.w.Handle, monitors);
                        placed[item] = match.w.Handle;
                    }
                }
            }
        }

        progress?.Report(report.Summary);
        ApplyLog.Write($"적용 끝 '{profile.Name}' — {report.Summary}");
        return report;
    }

    /// <summary>
    /// 재정렬 패스 (Windows 시작 직후 여러 번 호출).
    /// 배치했던 창이 다른 곳으로 옮겨졌으면(앱이 늦게 자기 위치를 복원) 다시 맞추고,
    /// 아직 못 찾은 항목은 그 사이 떠 있는 창이 있는지 다시 찾는다. 새로 실행하지는 않는다.
    /// </summary>
    /// <returns>다시 맞춘 창 수</returns>
    public int Realign(Profile profile, RestoreReport state)
    {
        var monitors = MonitorService.GetMonitors();
        var items = profile.Items.Where(i => i.Enabled).ToList();
        int count = 0;
        var claimed = new HashSet<IntPtr>(state.Placements.Values.Where(WindowMover.IsAlive));
        var missing = new List<LayoutItem>();

        foreach (var item in items)
        {
            if (state.Placements.TryGetValue(item, out var h) && WindowMover.IsAlive(h))
            {
                if (!IsDrifted(item, h, monitors)) continue;
                PlaceItem(item, h, monitors);
                count++;
                ApplyLog.Write($"  재정렬 {item.Name} — 위치가 바뀌어 다시 맞춤");
            }
            else missing.Add(item);
        }

        if (missing.Count > 0)
        {
            var current = WindowEnumerator.GetTopLevelWindows();
            var none = new HashSet<IntPtr>();
            var pids = new Dictionary<LayoutItem, int>();
            foreach (var (item, w) in Assign(missing, current, claimed, ExplorerPathsIfNeeded(missing), pids, none))
            {
                PlaceItem(item, w.Handle, monitors);
                state.Placements[item] = w.Handle;
                state.Issues.Remove(item);
                count++;
                ApplyLog.Write($"  재정렬 {item.Name} ← 늦게 뜬 창 {Describe(w)}");
            }
        }
        return count;
    }

    /// <summary>창이 저장된 위치·상태에서 벗어났는지</summary>
    private static bool IsDrifted(LayoutItem item, IntPtr h, IReadOnlyList<MonitorInfo> monitors)
    {
        var (rect, monitor) = MonitorService.MapToCurrent(item, monitors);
        return item.State switch
        {
            WindowShowState.Normal => Native.NativeMethods.IsIconic(h) || WindowMover.IsMaximized(h) ||
                                      !Near(WindowMover.GetVisibleBounds(h), rect),
            // 최대화는 상태뿐 아니라 "어느 모니터에서" 최대화됐는지도 확인
            WindowShowState.Maximized => !WindowMover.IsMaximized(h) ||
                                         MonitorService.FromWindow(h, monitors)?.Handle != monitor.Handle,
            _ => false,
        };
    }

    private static bool Near(RectI a, RectI b) =>
        Math.Abs(a.X - b.X) <= 2 && Math.Abs(a.Y - b.Y) <= 2 && Math.Abs(a.W - b.W) <= 2 && Math.Abs(a.H - b.H) <= 2;

    private static async Task<bool> TryLaunch(LayoutItem item, RestoreReport report, Dictionary<LayoutItem, int> pids,
        IProgress<string>? progress, CancellationToken ct)
    {
        try
        {
            if (item.DelayMs > 0) await Task.Delay(item.DelayMs, ct);
            progress?.Report($"실행: {item.Name}");
            pids[item] = Launcher.Launch(item);
            report.Launched++;
            ApplyLog.Write($"  실행 {item.Name} (pid {pids[item]})");
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Fail(report, item, $"실행 실패 — {ex.Message}");
            return false;
        }
    }

    private static void Fail(RestoreReport report, LayoutItem item, string reason)
    {
        report.Issues[item] = $"{item.Name}: {reason}";
        ApplyLog.Write($"  문제 {item.Name}: {reason}");
    }

    /// <summary>항목의 프로그램이 방금(RecentStartWindowSec 이내) 시작되었는지 — Windows 시작 프로그램이 아직 뜨는 중</summary>
    private bool IsStarting(LayoutItem item)
    {
        var proc = EffectiveProcessName(item);
        if (string.IsNullOrEmpty(proc)) return false;
        var since = DateTime.Now.AddSeconds(-RecentStartWindowSec);
        foreach (var p in Process.GetProcessesByName(proc))
        {
            using (p)
            {
                try { if (p.StartTime > since) return true; }
                catch { /* 권한 없는 프로세스 */ }
            }
        }
        return false;
    }

    private static string Describe(WindowInfo w) => $"{w.ProcessName} [{w.ClassName}] \"{Trunc(w.Title, 40)}\"";

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    private static readonly IReadOnlyDictionary<IntPtr, string> Empty = new Dictionary<IntPtr, string>();

    private static IReadOnlyDictionary<IntPtr, string> ExplorerPathsIfNeeded(IEnumerable<LayoutItem> items) =>
        items.Any(i => i.Kind == TargetKind.Folder) ? WindowEnumerator.GetExplorerFolderPaths() : Empty;

    private static void PlaceItem(LayoutItem item, IntPtr hwnd, IReadOnlyList<MonitorInfo> monitors)
    {
        var (rect, _) = MonitorService.MapToCurrent(item, monitors);
        WindowMover.Place(hwnd, rect, item.State);
    }

    /// <summary>
    /// 항목 × 창 점수를 모두 계산한 뒤 높은 점수부터 1:1로 배정 (같은 프로그램 창이 여러 개일 때 제목이 가장 비슷한 창끼리 짝지음)
    /// </summary>
    internal static List<(LayoutItem item, WindowInfo w)> Assign(
        IEnumerable<LayoutItem> items, IEnumerable<WindowInfo> windows, HashSet<IntPtr> claimed,
        IReadOnlyDictionary<IntPtr, string> explorerPaths, IReadOnlyDictionary<LayoutItem, int> pids,
        IReadOnlySet<IntPtr> freshSet)
    {
        var winList = windows.Where(w => !claimed.Contains(w.Handle)).ToList();
        var pairs = new List<(int score, int order, LayoutItem item, WindowInfo w)>();
        int order = 0;
        foreach (var item in items)
        {
            pids.TryGetValue(item, out int pid);
            foreach (var w in winList)
            {
                int s = Score(item, w, explorerPaths, pid, freshSet.Contains(w.Handle));
                if (s > 0) pairs.Add((s, order, item, w));
            }
            order++;
        }

        var result = new List<(LayoutItem, WindowInfo)>();
        var used = new HashSet<LayoutItem>();
        foreach (var p in pairs.OrderByDescending(p => p.score).ThenBy(p => p.order))
        {
            if (used.Contains(p.item) || claimed.Contains(p.w.Handle)) continue;
            used.Add(p.item);
            claimed.Add(p.w.Handle);
            result.Add((p.item, p.w));
        }
        return result;
    }

    internal static string EffectiveProcessName(LayoutItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.ProcessName)) return item.ProcessName.Trim();
        if (item.Kind == TargetKind.App && Launcher.Expand(item.Target).EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return Path.GetFileNameWithoutExtension(Launcher.Expand(item.Target));
        if (item.Kind is TargetKind.Url or TargetKind.File && !string.IsNullOrWhiteSpace(item.BrowserPath))
            return Path.GetFileNameWithoutExtension(Launcher.Expand(item.BrowserPath));
        return "";
    }

    internal static int Score(LayoutItem item, WindowInfo w, IReadOnlyDictionary<IntPtr, string> explorerPaths, int launchedPid, bool fresh)
    {
        const StringComparison OIC = StringComparison.OrdinalIgnoreCase;
        if (!string.IsNullOrWhiteSpace(item.TitleMatch) && !w.Title.Contains(item.TitleMatch.Trim(), OIC))
            return 0;

        var proc = EffectiveProcessName(item);
        bool procOk = string.IsNullOrEmpty(proc) || proc.Equals(w.ProcessName, OIC);
        int bonus = launchedPid != 0 && w.ProcessId == launchedPid ? 30 : 0;

        switch (item.Kind)
        {
            case TargetKind.Folder:
            {
                if (!LayoutCapture.IsExplorerWindow(w)) return 0;
                if (explorerPaths.TryGetValue(w.Handle, out var path) && WindowEnumerator.SamePath(path, item.Target))
                    return 100;
                var folderName = Path.GetFileName(Launcher.Expand(item.Target).TrimEnd('\\'));
                if (fresh && !string.IsNullOrEmpty(folderName) && w.Title.Equals(folderName, OIC)) return 40;
                return 0;
            }
            case TargetKind.File:
            {
                if (!procOk) return 0;
                // 파일 이름이 창 제목에 들어 있는 창만 — 다른 문서를 연 엑셀 창은 건드리지 않고 이 파일을 새로 연다
                var stem = DocumentResolver.FileStem(item.Target);
                if (string.IsNullOrEmpty(stem)) return 0;
                return w.Title.Contains(stem, OIC) ? 60 + bonus + TitleScore(item.CapturedTitle, w.Title, false) : 0;
            }
            case TargetKind.Url:
            {
                bool browser = string.IsNullOrEmpty(proc) ? WindowEnumerator.BrowserProcesses.Contains(w.ProcessName) : procOk;
                if (!browser) return 0;
                int ts = TitleScore(item.CapturedTitle, w.Title, true);
                // URL 이 지정된 항목은, 제목이 비슷한 기존 창이 있을 때만 재사용 (아니면 새 창으로 연다)
                if (!fresh && !string.IsNullOrWhiteSpace(item.Target) && string.IsNullOrWhiteSpace(item.TitleMatch) && ts == 0)
                    return 0;
                return 10 + ts + bonus + (fresh ? 5 : 0);
            }
            default: // App, WindowOnly
            {
                if (!procOk) return 0;
                if (string.IsNullOrEmpty(proc) && string.IsNullOrWhiteSpace(item.TitleMatch)) return 0;
                int s = 10 + bonus + TitleScore(item.CapturedTitle, w.Title, false);
                if (!string.IsNullOrEmpty(item.WindowClass) && item.WindowClass == w.ClassName) s += 5;
                return s;
            }
        }
    }

    internal static int TitleScore(string captured, string actual, bool stripSuffix)
    {
        if (string.IsNullOrWhiteSpace(captured) || string.IsNullOrWhiteSpace(actual)) return 0;
        var a = stripSuffix ? LayoutCapture.StripAppSuffix(captured) : captured.Trim();
        var b = stripSuffix ? LayoutCapture.StripAppSuffix(actual) : actual.Trim();
        if (a.Equals(b, StringComparison.OrdinalIgnoreCase)) return 20;
        var ta = Tokens(a);
        var tb = Tokens(b);
        int overlap = ta.Count(tb.Contains);
        return Math.Min(15, overlap * 3);
    }

    private static HashSet<string> Tokens(string s)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cur = new System.Text.StringBuilder();
        foreach (var ch in s + " ")
        {
            if (char.IsLetterOrDigit(ch)) cur.Append(ch);
            else
            {
                if (cur.Length >= 2) set.Add(cur.ToString());
                cur.Clear();
            }
        }
        return set;
    }
}
