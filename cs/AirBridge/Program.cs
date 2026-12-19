using System.Diagnostics;
using System.Text;

namespace AirBridge;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        // 任何未处理异常都落盘，方便事后定位（而不是窗口一黑没线索）
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Report(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);

        // 无界面自检：向指定 IP 推一路 RTP，跑若干秒就退出。用来在不碰电视的情况下验证抓屏/打包/码流。
        int at = Array.IndexOf(args, "--rtp");
        if (at >= 0 && at + 1 < args.Length)
        {
            int secs = 6;
            int si = Array.IndexOf(args, "--secs");
            if (si >= 0 && si + 1 < args.Length) int.TryParse(args[si + 1], out secs);
            string q = "auto";
            int qi = Array.IndexOf(args, "--quality");
            if (qi >= 0 && qi + 1 < args.Length) q = args[qi + 1];
            bool test = Array.IndexOf(args, "--src") >= 0 &&
                        Array.IndexOf(args, "--src") + 1 < args.Length &&
                        args[Array.IndexOf(args, "--src") + 1] == "test";

            // --capture auto|native|ffmpeg ；native 模式禁止静默退回 ffmpeg（测性能必须用这个）
            string cap = "auto";
            int ci = Array.IndexOf(args, "--capture");
            if (ci >= 0 && ci + 1 < args.Length) cap = args[ci + 1];

            MirrorSelfTest(args[at + 1], q, Math.Max(1, secs), test,
                           cap != "ffmpeg", cap == "native").GetAwaiter().GetResult();
            return;
        }

        try
        {
            Application.Run(new MainForm(args));
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    static async Task MirrorSelfTest(string host, string quality, int secs, bool testSource,
                                     bool useNative, bool strictNative)
    {
        Media.Locate();
        if (!useNative) ScreenCast.Probe();
        Console.WriteLine($"native  = {MirrorEngine.NativeExe ?? "not found"} ({MirrorEngine.NativeInfo()})");
        Console.WriteLine($"ffmpeg  = {Media.Ffmpeg}");
        Console.WriteLine($"capture = {(useNative ? (strictNative ? "native(strict)" : "native→ffmpeg") : "ffmpeg")}" +
                          $"  testSource = {testSource}");

        using var m = new MirrorEngine { TestSource = testSource, UseNative = useNative, StrictNative = strictNative };
        bool ok = await m.StartAsync(host, quality, ScreenCast.HwOk, ScreenCast.DdaOk);
        Console.WriteLine(ok ? "START OK backend=" + m.Backend : "START FAIL: " + m.Error);
        if (!ok) return;

        var sdp = Path.Combine(AppContext.BaseDirectory, MirrorEngine.SdpName);
        File.WriteAllText(sdp, m.Sdp());
        Console.WriteLine("SDP = " + sdp);

        var proc = Process.GetCurrentProcess();
        var cpu0 = proc.TotalProcessorTime;
        var t0 = DateTime.UtcNow;
        long frames0 = m.FramesTotal;

        for (int i = 0; i < secs; i++)
        {
            await Task.Delay(1000);
            Console.WriteLine($"t={i + 1}s  {m.Width}x{m.Height}@{m.Fps}  frames={m.FramesTotal}  " +
                              $"fps={m.FpsNow}  {m.KbpsNow}kbps  enc={m.EncodeMs:0.0}ms  " +
                              $"pending={m.EncoderPending}  ack={(m.Confirmed ? m.ConfirmedFrom : "no")}  " +
                              $"target={m.TargetKbps}  retx={m.Retransmits}/{m.RetransmitRequested}  " +
                              $"tvloss={m.TvUnrecovered}  tvrec={m.TvRecovered}  audrec={m.TvAudioRecovered}  " +
                              $"kf={m.KeyframeRequests}  restarts={m.Restarts}");
        }

        var cpu = proc.TotalProcessorTime - cpu0;
        var wall = (DateTime.UtcNow - t0).TotalSeconds;
        long frames = m.FramesTotal - frames0;
        Console.WriteLine($"DONE backend={m.Backend} frames={frames} fps={frames / wall:0.00} " +
                          $"cpu={cpu.TotalSeconds:0.00}s ({(cpu.TotalSeconds / wall / Environment.ProcessorCount) * 100:0.0}% of 4 threads) " +
                          $"packets={m.Packets} bytes={m.PayloadBytes}");
        File.WriteAllText(sdp, m.Sdp());
        m.Stop();
    }

    static void Report(Exception ex)
    {
        if (ex == null) return;
        try
        {
            var log = Path.Combine(AppContext.BaseDirectory, "airbridge-error.log");
            var sb = new StringBuilder();
            sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex.GetType().Name}");
            sb.AppendLine(ex.Message);
            sb.AppendLine(ex.StackTrace);
            sb.AppendLine(new string('-', 60));
            File.AppendAllText(log, sb.ToString());
        }
        catch { }

        MessageBox.Show("出错了：\n" + ex.Message, "AirBridge",
            MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
