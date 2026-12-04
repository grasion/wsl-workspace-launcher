using System;
using System.IO;

namespace WorkspaceLauncher.Core;

/// <summary>
/// 레이아웃 적용 기록 (%APPDATA%\WorkspaceLauncher\apply.log).
/// Windows 시작 시 적용은 화면에 보이지 않으므로, 무엇이 왜 안 됐는지 나중에 확인할 수 있게 남긴다.
/// </summary>
public static class ApplyLog
{
    private static readonly object Gate = new();
    private const long MaxBytes = 1_000_000;

    public static string FilePath => Path.Combine(ProfileStore.DataDir, "apply.log");

    public static void Write(string line)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(ProfileStore.DataDir);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > MaxBytes)
                    File.Move(FilePath, FilePath + ".old", overwrite: true);
                File.AppendAllText(FilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {line}{Environment.NewLine}");
            }
        }
        catch { /* 기록 실패는 무시 */ }
    }
}
