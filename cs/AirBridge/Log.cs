using System.Text;

namespace AirBridge;

/// <summary>极简日志：写 %TEMP%\AirBridge.log，出问题时能直接看程序走到哪一步。</summary>
public static class Log
{
    public static readonly string File =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AirBridge.log");

    static readonly object Gate = new();

    public static void W(string msg)
    {
        try
        {
            lock (Gate)
                System.IO.File.AppendAllText(File,
                    $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}", Encoding.UTF8);
        }
        catch { }
    }

    public static void Clear()
    {
        try { System.IO.File.Delete(File); } catch { }
    }
}
