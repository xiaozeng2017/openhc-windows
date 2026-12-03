using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("OpenHC Windows")]
[assembly: System.Reflection.AssemblyDescription("把 Windows 电脑当成 HiCar 车机")]
[assembly: System.Reflection.AssemblyCompany("豆包有限公司")]
[assembly: System.Reflection.AssemblyProduct("OpenHC Windows")]
[assembly: System.Reflection.AssemblyCopyright("Copyright © 豆包有限公司 2026")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]

/**
 * 本机配置：路径、蓝牙地址、车机名、热点账号全部从 exe 同目录的 config.json 读，
 * 没写的键就落回下面的默认值。默认值是通用占位，别照抄去连自己的手机。
 */
internal static class Cfg
{
    private static readonly System.Collections.Generic.Dictionary<string, string> map =
        new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    static Cfg()
    {
        try
        {
            string path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
            if (System.IO.File.Exists(path))
            {
                // 不引 JSON 库：只认 "键": "值" 这种最朴素的写法。
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                    System.IO.File.ReadAllText(path), "\"([^\"]+)\"\\s*:\\s*\"([^\"]*)\""))
                {
                    map[m.Groups[1].Value] = m.Groups[2].Value;
                }
            }
        }
        catch { }
    }

    public static string Get(string key, string fallback)
    {
        string v;
        return map.TryGetValue(key, out v) && v.Length > 0 ? v : fallback;
    }

    public static string Root { get { return Get("root", @"D:\toolchain"); } }
    public static string BtDir { get { return Get("btDir", System.IO.Path.Combine(Root, "bt")); } }
    public static string BtMac { get { return Get("btMac", "00:11:22:33:44:55"); } }
    public static string Title { get { return Get("title", "OpenHC Windows 测试车机"); } }
    public static string CarName { get { return Get("carName", "OPENHC-HICAR-TEST"); } }
    public static string Pin { get { return Get("pin", "246813"); } }
    public static string Ssid { get { return Get("ssid", "OPENHC-HICAR"); } }
    public static string Pass { get { return Get("pass", "openhc12345"); } }
    public static string CarIp { get { return Get("carIp", "192.168.137.1"); } }
    public static string Python { get { return Get("python", "python"); } }
    public static string JavaHome { get { return Get("javaHome", ""); } }
    public static string ReceiverBat { get { return Get("receiverBat", ""); } }
    public static string Identity { get { return Get("identity", ""); } }
    public static string Ffmpeg { get { return Get("ffmpeg", "ffmpeg"); } }
    public static string QrFallback { get { return Get("qrFallback", ""); } }
}
public class MiddleSwitch : IMessageFilter
{
    public Form main;
    public Form screen;
    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg != 0x207) return false;
        if (screen == null || main == null) return false;
        if (screen.Visible)
        {
            screen.Hide();
            main.Show();
            main.Activate();
        }
        else
        {
            main.Hide();
            screen.Show();
            screen.Activate();
        }
        return true;
    }
}

internal static class FullscreenToggle
{
    private static readonly System.Collections.Generic.Dictionary<Form, FormBorderStyle> origin =
        new System.Collections.Generic.Dictionary<Form, FormBorderStyle>();

    public static void Handle(Form f, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F11)
        {
            if (f.FormBorderStyle == FormBorderStyle.None) Restore(f); else Go(f);
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }
        if (e.KeyCode == Keys.Escape && f.FormBorderStyle == FormBorderStyle.None)
        {
            Restore(f);
            e.Handled = true;
            e.SuppressKeyPress = true;
        }
    }

    private static void Go(Form f)
    {
        if (!origin.ContainsKey(f)) origin[f] = f.FormBorderStyle;
        f.FormBorderStyle = FormBorderStyle.None;
        f.WindowState = FormWindowState.Maximized;
    }

    private static void Restore(Form f)
    {
        FormBorderStyle style;
        f.FormBorderStyle = origin.TryGetValue(f, out style) ? style : FormBorderStyle.Sizable;
        f.WindowState = FormWindowState.Normal;
    }
}

public class ScreenForm : Form{
    public Label overlay;
    public Panel canvas;
    public PictureBox video;

    public ScreenForm()
    {
        Text = "HiCar 投屏 · " + Cfg.Title;
        ClientSize = new Size(1000, 580);
        MinimumSize = new Size(480, 270);
        BackColor = Color.Black;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        KeyPreview = true;
        KeyDown += delegate (object s, KeyEventArgs e) { FullscreenToggle.Handle(this, e); };

        canvas = new Panel();
        canvas.Dock = DockStyle.Fill;
        canvas.BackColor = Color.Black;
        Controls.Add(canvas);

        video = new PictureBox();
        video.Dock = DockStyle.Fill;
        video.SizeMode = PictureBoxSizeMode.Zoom;
        video.BackColor = Color.Black;
        video.Visible = false;
        canvas.Controls.Add(video);

        overlay = new Label();
        overlay.Dock = DockStyle.Fill;
        overlay.TextAlign = ContentAlignment.MiddleCenter;
        overlay.ForeColor = Color.FromArgb(64, 72, 86);
        overlay.Font = new Font("Microsoft YaHei", 18f);
        overlay.Text = "等待手机画面…\r\n\r\n手机连上后，这里会显示投屏\r\n按鼠标中键收起这个窗口";
        canvas.Controls.Add(overlay);

        // 关掉投屏窗只隐藏，不退出进程：进程一退，下次启动的 KillOld 会把后端整套杀掉。
        FormClosing += delegate(object s, FormClosingEventArgs e)
        {
            if (!HeadUnit.QuitRequested)
            {
                e.Cancel = true;
                Hide();
            }
        };
    }
}

public class HeadUnit : Form
{
    private System.Windows.Forms.Timer timer;
    private Label statusLabel;
    private PictureBox qrBox;
    private PictureBox mainVideo;
    private Label noVideo;
    private Label statusPill;
    private Label fpsLabel;
    private System.Windows.Forms.Timer watchdog;
    private int lastFrameCount;
    private DateTime lastFpsAt = DateTime.Now;
    private DateTime lastFrameAt = DateTime.MinValue;
    private DateTime backendCooldownUntil = DateTime.MinValue;
    private DateTime ffmpegCooldownUntil = DateTime.MinValue;
    private DateTime startedAt = DateTime.Now;
    private ScreenForm screenForm;
    private DateTime qrStamp = DateTime.MinValue;
    private static readonly string LogPath = System.IO.Path.Combine(Cfg.BtDir, "bridge.log");
    private static readonly string QrPath = System.IO.Path.Combine(Cfg.BtDir, "qr-live.png");

    private Process ffmpeg;
    private Stream ffIn;
    private Stream ffOut;
    private TcpClient inputLink;
    private StreamWriter inputOut;
    private int frameCount;
    private int feedCount;
    // 超过 0 表示 UI 线程还有一帧没贴完：这时新帧直接丢掉，绝不再往消息队列里堆。
    private int framePending;
    private int touchCount;
    /** 鼠标左键当前是否按着。用来在鼠标移出控件时补发 UP，避免编码器留下"幽灵按下"。 */
    private bool pressing;
    /**
     * 手机真实屏幕宽高（从 bridge.log 的 `JVM PHONE 1128x2444` 读出来）。
     * HiCar 是 MIRROR 镜像，竖着的手机塞进横向画面里只会占中间一条，两边是黑边；
     * 触摸坐标必须先落到那条内容上，否则整幅宽度按鼠标算，手感就是"轻轻一划飞出去"。
     */
    private int phoneW;
    private int phoneH;

    /** 只有托盘菜单里的「退出」才置 true；其余关闭动作一律只隐藏窗口，不结束进程。 */
    public static bool QuitRequested = false;

    /** 版本号：界面、文件属性、安装包三处保持一致。 */
    public const string Version = "1.0";

    /** 只画界面、不拉后端也不开端口，给截图和排版检查用。 */
    public static bool UiPreview = false;

    public HeadUnit()
    {
        // 点 X 只隐藏窗口。否则 Application.Run 返回、进程结束、互斥锁释放，
        // 下次双击就是新实例，StartBackend() -> KillOld() 会把 java/LinkBridge/ffmpeg 全部杀掉。
        FormClosing += delegate(object s, FormClosingEventArgs e)
        {
            if (!QuitRequested)
            {
                e.Cancel = true;
                Hide();
            }
        };

        Text = "OpenHC Windows " + Version + " · HiCar 车机端";
        ClientSize = new Size(980, 640);
        BackColor = Color.FromArgb(13, 16, 21);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        KeyPreview = true;
        KeyDown += delegate (object s, KeyEventArgs e) { FullscreenToggle.Handle(this, e); };
        MaximizeBox = false;

        // 左上角的小标识：一块深蓝方块，压着两个白字，比纯文字标题更像一个软件
        Panel logo = new Panel();
        logo.Bounds = new Rectangle(24, 20, 44, 44);
        logo.BackColor = Color.FromArgb(47, 129, 247);
        Controls.Add(logo);
        Label logoText = new Label();
        logoText.Text = "HC";
        logoText.Dock = DockStyle.Fill;
        logoText.TextAlign = ContentAlignment.MiddleCenter;
        logoText.ForeColor = Color.White;
        logoText.Font = new Font("Segoe UI", 15f, FontStyle.Bold);
        logo.Controls.Add(logoText);

        Label title = new Label();
        title.Text = "OpenHC Windows";
        title.ForeColor = Color.FromArgb(230, 237, 243);
        title.Font = new Font("Microsoft YaHei", 17f, FontStyle.Bold);
        title.Bounds = new Rectangle(82, 16, 400, 32);
        Controls.Add(title);

        Label ver = new Label();
        ver.Text = "v" + Version;
        ver.ForeColor = Color.FromArgb(125, 133, 144);
        ver.Font = new Font("Consolas", 9f);
        ver.Bounds = new Rectangle(356, 27, 60, 20);
        Controls.Add(ver);

        statusPill = new Label();
        statusPill.Text = "●  等待手机";
        statusPill.TextAlign = ContentAlignment.MiddleCenter;
        statusPill.ForeColor = Color.FromArgb(139, 148, 158);
        statusPill.BackColor = Color.FromArgb(26, 32, 40);
        statusPill.Font = new Font("Microsoft YaHei", 9.5f);
        statusPill.Bounds = new Rectangle(780, 20, 176, 30);
        Controls.Add(statusPill);

        Label hint = new Label();
        hint.Text = "手机扫左侧二维码    按鼠标中键 → 打开投屏窗口";
        hint.ForeColor = Color.FromArgb(110, 118, 129);
        hint.Font = new Font("Microsoft YaHei", 9f);
        hint.Bounds = new Rectangle(84, 47, 660, 20);
        Controls.Add(hint);

        Panel divider = new Panel();
        divider.Bounds = new Rectangle(0, 80, 980, 1);
        divider.BackColor = Color.FromArgb(31, 36, 44);
        Controls.Add(divider);

        Card qrCard = new Card();
        qrCard.Bounds = new Rectangle(24, 100, 344, 388);
        Controls.Add(qrCard);

        qrBox = new PictureBox();
        qrBox.Bounds = new Rectangle(16, 44, 312, 312);
        qrBox.SizeMode = PictureBoxSizeMode.Zoom;
        qrBox.BackColor = Color.White;
        try { if (File.Exists(Cfg.QrFallback)) qrBox.Image = Image.FromFile(Cfg.QrFallback); } catch { }
        qrCard.Controls.Add(qrBox);

        Label qrCap = new Label();
        qrCap.Text = "扫码连接";
        qrCap.ForeColor = Color.FromArgb(201, 209, 217);
        qrCap.Font = new Font("Microsoft YaHei", 10.5f, FontStyle.Bold);
        qrCap.Bounds = new Rectangle(18, 14, 240, 24);
        qrCard.Controls.Add(qrCap);

        Card videoCard = new Card();
        videoCard.Bounds = new Rectangle(384, 100, 572, 388);
        Controls.Add(videoCard);

        Label vidCap = new Label();
        vidCap.Text = "手机画面";
        vidCap.ForeColor = Color.FromArgb(201, 209, 217);
        vidCap.Font = new Font("Microsoft YaHei", 10.5f, FontStyle.Bold);
        vidCap.Bounds = new Rectangle(18, 14, 240, 24);
        videoCard.Controls.Add(vidCap);

        fpsLabel = new Label();
        fpsLabel.Text = "0 fps";
        fpsLabel.TextAlign = ContentAlignment.MiddleRight;
        fpsLabel.ForeColor = Color.FromArgb(88, 96, 105);
        fpsLabel.Font = new Font("Consolas", 9f);
        fpsLabel.Bounds = new Rectangle(430, 14, 124, 24);
        videoCard.Controls.Add(fpsLabel);

        Panel screen = new Panel();
        screen.Bounds = new Rectangle(16, 46, 540, 326);
        screen.BackColor = Color.FromArgb(5, 7, 10);
        videoCard.Controls.Add(screen);

        mainVideo = new PictureBox();
        mainVideo.Dock = DockStyle.Fill;
        mainVideo.SizeMode = PictureBoxSizeMode.Zoom;
        mainVideo.BackColor = Color.Black;
        mainVideo.Visible = false;
        screen.Controls.Add(mainVideo);

        noVideo = new Label();
        noVideo.Text = "还没连上手机\r\n连上后这里会显示画面";
        noVideo.ForeColor = Color.FromArgb(70, 80, 95);
        noVideo.Font = new Font("Microsoft YaHei", 13f);
        noVideo.AutoSize = false;
        noVideo.TextAlign = ContentAlignment.MiddleCenter;
        noVideo.Dock = DockStyle.Fill;
        screen.Controls.Add(noVideo);

        Card logCard = new Card();
        logCard.Bounds = new Rectangle(24, 504, 932, 92);
        Controls.Add(logCard);

        statusLabel = new Label();
        statusLabel.ForeColor = Color.FromArgb(110, 190, 150);
        statusLabel.Font = new Font("Consolas", 8.5f);
        statusLabel.Bounds = new Rectangle(14, 10, 904, 72);
        statusLabel.Text = "启动中…";
        logCard.Controls.Add(statusLabel);

        Label bottom = new Label();
        bottom.Text = "车机名 " + Cfg.CarName + "    蓝牙 " + Cfg.BtMac + "    连接码 " + Cfg.Pin + "    热点 " + Cfg.Ssid + " / " + Cfg.Pass + "    IP " + Cfg.CarIp;
        bottom.ForeColor = Color.FromArgb(77, 85, 96);
        bottom.Font = new Font("Microsoft YaHei", 8.5f);
        bottom.Bounds = new Rectangle(24, 606, 640, 20);
        Controls.Add(bottom);

        Label sign = new Label();
        sign.Text = "豆包有限公司  ·  " + Version;
        sign.TextAlign = ContentAlignment.MiddleRight;
        sign.ForeColor = Color.FromArgb(58, 65, 75);
        sign.Font = new Font("Microsoft YaHei", 8.5f);
        sign.Bounds = new Rectangle(700, 606, 256, 20);
        Controls.Add(sign);

        screenForm = new ScreenForm();
        MiddleSwitch filter = new MiddleSwitch();
        filter.main = this;
        filter.screen = screenForm;
        Application.AddMessageFilter(filter);

        mainVideo.MouseDown += delegate (object s, MouseEventArgs e) { pressing = true; TouchFrom(mainVideo, "DOWN", e.X, e.Y); };
        // 只有按住时才发 MOVE：鼠标蹭过去没按键就发 MOVE，JVM 的 UIBC 编码器会抛
        // "移动前必须先按下"，整个协议线程跟着完蛋，画面当场停住。
        mainVideo.MouseMove += delegate (object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) TouchFrom(mainVideo, "MOVE", e.X, e.Y); };
        mainVideo.MouseUp += delegate (object s, MouseEventArgs e) { pressing = false; TouchFrom(mainVideo, "UP", e.X, e.Y); };
        // 拖到窗口外松手不会进 MouseUp，必须在这里补一次 UP，否则编码器一直以为还按着。
        mainVideo.MouseLeave += delegate (object s, EventArgs e) { if (pressing) { pressing = false; TouchFrom(mainVideo, "UP", 0, 0); } };
        screenForm.video.MouseDown += delegate (object s, MouseEventArgs e) { pressing = true; TouchFrom(screenForm.video, "DOWN", e.X, e.Y); };
        screenForm.video.MouseMove += delegate (object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) TouchFrom(screenForm.video, "MOVE", e.X, e.Y); };
        screenForm.video.MouseUp += delegate (object s, MouseEventArgs e) { pressing = false; TouchFrom(screenForm.video, "UP", e.X, e.Y); };
        screenForm.video.MouseLeave += delegate (object s, EventArgs e) { if (pressing) { pressing = false; TouchFrom(screenForm.video, "UP", 0, 0); } };

        timer = new System.Windows.Forms.Timer();
        timer.Interval = 1200;
        timer.Tick += delegate { RefreshStatus(); };
        timer.Start();

        StartWatchdog();
        if (!UiPreview)
        {
            StartFfmpeg();
            StartFrameServer();
        }
    }

    /**
     * 带描边的小卡片。WinForms 没有圆角容器，就用整块底色 + 一圈 1px 描边，
     * 深色底下比纯 Panel 干净，也不会把子控件裁掉。
     */
    public class Card : Panel
    {
        public Color FillColor = Color.FromArgb(21, 26, 33);
        public Color LineColor = Color.FromArgb(32, 38, 47);

        public Card()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = FillColor;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(FillColor);
            using (Pen p = new Pen(LineColor)) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
        }
    }

    /**
     * 看门狗：只做两件安全的事。
     * 1) ffmpeg 进程没了就重启它——解码器崩溃不该连带把会话一起拖死；
     * 2) java 或 LinkBridge 没了才认为"会话已经断了"，整套后端重来。
     * 绝不在会话还活着的时候去碰后端，否则就是自己把手机踢下线。
     */
    private void StartWatchdog()
    {
        watchdog = new System.Windows.Forms.Timer();
        watchdog.Interval = 3000;
        watchdog.Tick += delegate { WatchdogTick(); };
        watchdog.Start();
    }

    private void WatchdogTick()
    {
        // 刚启动的那 20 秒 java 还在加载，别急着判定它死了
        if ((DateTime.Now - startedAt).TotalSeconds < 20) return;

        try
        {
            if (ffmpeg == null || ffmpeg.HasExited)
            {
                if (DateTime.Now >= ffmpegCooldownUntil)
                {
                    ffmpegCooldownUntil = DateTime.Now.AddSeconds(8);
                    AppendLocalLog("看门狗：ffmpeg 不在了，重启解码器");
                    StartFfmpeg();
                }
            }
        }
        catch { }

        try
        {
            bool javaAlive = Process.GetProcessesByName("java").Length > 0;
            bool bridgeAlive = Process.GetProcessesByName("LinkBridge").Length > 0;
            if (!javaAlive || !bridgeAlive)
            {
                if (DateTime.Now >= backendCooldownUntil)
                {
                    backendCooldownUntil = DateTime.Now.AddSeconds(25);
                    lastFrameAt = DateTime.MinValue;
                    AppendLocalLog("看门狗：后端进程不在了，重新拉起整套");
                    ThreadPool.QueueUserWorkItem(delegate { StartBackend(); });
                }
            }
        }
        catch { }
    }

    private static void AppendLocalLog(string text)
    {
        try
        {
            File.AppendAllText(Path.Combine(Cfg.BtDir, "watchdog.log"),
                DateTime.Now.ToString("HH:mm:ss") + "  " + text + "\r\n");
        }
        catch { }
    }

    private void RefreshStatus()
    {
        try
        {
            // 会话跑久了日志能到上百 MB，整份读进来每 1.2 秒一次，主线程会被拖到卡顿。
            // 只读尾巴，够显示最后几行、也够捞握手那行。
            string[] lines = TailLines(LogPath, 64 * 1024);
            StringBuilder sb = new StringBuilder();
            int shown = 0;
            for (int i = 0; i < lines.Length && shown < 6; i++)
            {
                string one = lines[lines.Length - 1 - i];
                if (one == null || one.Length == 0) continue;
                sb.Insert(0, one + "\r\n");
                shown++;
            }
            statusLabel.Text = sb.Length == 0 ? "日志还是空的" : sb.ToString();

            // 手机屏幕尺寸只由握手那一行给，扫最近几十行就够，别整份日志来回翻。
            for (int i = lines.Length - 1; i >= 0 && i >= lines.Length - 80; i--)
            {
                string line = lines[i];
                int at = line.IndexOf("JVM PHONE ");
                if (at < 0) continue;
                int space = line.IndexOf(' ', at + 10);
                string size = space > 0 ? line.Substring(at + 10, space - at - 10) : line.Substring(at + 10);
                string[] wh = size.Split('x');
                int w, h;
                if (wh.Length == 2 && int.TryParse(wh[0], out w) && int.TryParse(wh[1], out h) && w > 0 && h > 0)
                {
                    phoneW = w;
                    phoneH = h;
                }
                break;
            }
        }
        catch
        {
            statusLabel.Text = "日志尚不可读";
        }

        try
        {
            FileInfo fi = new FileInfo(QrPath);
            if (fi.Exists && fi.LastWriteTime != qrStamp)
            {
                qrStamp = fi.LastWriteTime;
                using (FileStream fs = new FileStream(QrPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    Bitmap bmp = new Bitmap(Image.FromStream(fs));
                    if (qrBox.Image != null) qrBox.Image.Dispose();
                    qrBox.Image = bmp;
                }
            }
        }
        catch { }

        // 顶部状态灯：3 秒内收到过帧才算在投屏，否则显示等待
        double idle = lastFrameAt == DateTime.MinValue ? 9999 : (DateTime.Now - lastFrameAt).TotalSeconds;
        if (idle < 3)
        {
            statusPill.Text = "●  已连接";
            statusPill.ForeColor = Color.FromArgb(63, 185, 80);
        }
        else
        {
            statusPill.Text = "●  等待手机";
            statusPill.ForeColor = Color.FromArgb(139, 148, 158);
        }

        // 帧率用两次刷新的差值算，不去数"每秒"，UI 一卡也不会得出假数字
        double span = (DateTime.Now - lastFpsAt).TotalSeconds;
        if (span >= 1.0)
        {
            int fps = (int)Math.Round((frameCount - lastFrameCount) / span);
            fpsLabel.Text = fps + " fps";
            lastFpsAt = DateTime.Now;
            lastFrameCount = frameCount;
        }
    }

    /** 只读文件尾巴。日志上百 MB 时，整份读是主线程卡顿的主要来源之一。 */
    private static string[] TailLines(string path, int maxBytes)
    {
        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            long len = fs.Length;
            int size = (int)Math.Min(len, (long)maxBytes);
            fs.Seek(len - size, SeekOrigin.Begin);
            byte[] buf = new byte[size];
            int read = 0;
            while (read < size)
            {
                int n = fs.Read(buf, read, size - read);
                if (n <= 0) break;
                read += n;
            }
            string text = Encoding.UTF8.GetString(buf, 0, read);
            string[] raw = text.Split(new string[] { "\r\n", "\n" }, StringSplitOptions.None);
            // 从中间截断的第一行多半是半截句子，丢掉
            if (len > size && raw.Length > 0) raw[0] = "";
            return raw;
        }
    }

    private void StartFfmpeg()
    {
        try
        {
            // 重启前先收掉旧进程，不然连着崩几次会攒下一堆 ffmpeg
            try
            {
                if (ffmpeg != null && !ffmpeg.HasExited) ffmpeg.Kill();
            }
            catch { }
            try { if (ffIn != null) ffIn.Dispose(); } catch { }
            try { if (ffOut != null) ffOut.Dispose(); } catch { }
            ffIn = null;
            ffOut = null;

            ProcessStartInfo psi = new ProcessStartInfo(
                Cfg.Ffmpeg,
                "-hide_banner -loglevel error -probesize 32 -analyzeduration 0 -f h264 -i pipe:0 -f image2pipe -vcodec mjpeg -q:v 8 pipe:1");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            ffmpeg = Process.Start(psi);
            ffIn = ffmpeg.StandardInput.BaseStream;
            ffOut = ffmpeg.StandardOutput.BaseStream;
            Thread reader = new Thread(ReadFrames);
            reader.IsBackground = true;
            reader.Start();
            Thread err = new Thread(ReadStderr);
            err.IsBackground = true;
            err.Start();
        }
        catch { }
    }

    private void StartFrameServer()
    {
        Thread server = new Thread(delegate ()
        {
            try
            {
                TcpListener l = new TcpListener(IPAddress.Loopback, 7800);
                l.Start();
                while (true)
                {
                    TcpClient c = l.AcceptTcpClient();
                    c.NoDelay = true;
                    Thread t = new Thread(delegate () { FeedFfmpeg(c); });
                    t.IsBackground = true;
                    t.Start();
                }
            }
            catch { }
        });
        server.IsBackground = true;
        server.Start();
    }

    private void FeedFfmpeg(TcpClient c)
    {
        StreamReader reader = new StreamReader(c.GetStream(), Encoding.UTF8);
        while (true)
        {
            string line;
            try { line = reader.ReadLine(); } catch { return; }
            if (line == null) return;
            if (line.StartsWith("video\t"))
            {
                byte[] frame = Unhex(line.Substring(6));
                feedCount++;
                if (feedCount % 20 == 1)
                {
                    try { File.AppendAllText(System.IO.Path.Combine(Cfg.BtDir, "ui-feed.log"), "feed " + feedCount + " bytes=" + (frame == null ? -1 : frame.Length) + " ffIn=" + (ffIn != null) + "\r\n"); } catch { }
                }
                if (frame == null || ffIn == null) continue;
                try { ffIn.Write(frame, 0, frame.Length); ffIn.Flush(); } catch { return; }
            }
        }
    }

    private void ReadStderr()
    {
        try
        {
            StreamReader r = ffmpeg.StandardError;
            while (true)
            {
                string line = r.ReadLine();
                if (line == null) return;
                try { File.AppendAllText(System.IO.Path.Combine(Cfg.BtDir, "ui-ffmpeg.log"), line + "\r\n"); } catch { }
            }
        }
        catch { }
    }

    private void ReadFrames()
    {
        byte[] chunk = new byte[32768];
        byte[] acc = new byte[1 << 21];
        int len = 0;
        while (true)
        {
            int n;
            try { n = ffOut.Read(chunk, 0, chunk.Length); } catch { break; }
            if (n <= 0) break;
            if (len + n > acc.Length)
            {
                byte[] bigger = new byte[Math.Max(acc.Length * 2, len + n)];
                Buffer.BlockCopy(acc, 0, bigger, 0, len);
                acc = bigger;
            }
            Buffer.BlockCopy(chunk, 0, acc, len, n);
            len += n;

            while (true)
            {
                int soi = -1;
                for (int i = 0; i + 1 < len; i++)
                {
                    if (acc[i] == (byte)0xFF && acc[i + 1] == (byte)0xD8) { soi = i; break; }
                }
                if (soi < 0) { len = 0; break; }
                int eoi = -1;
                for (int i = soi + 2; i + 1 < len; i++)
                {
                    if (acc[i] == (byte)0xFF && acc[i + 1] == (byte)0xD9) { eoi = i; break; }
                }
                if (eoi < 0)
                {
                    if (soi > 0) { Buffer.BlockCopy(acc, soi, acc, 0, len - soi); len -= soi; }
                    break;
                }
                int jlen = eoi + 2 - soi;
                byte[] jpg = new byte[jlen];
                Buffer.BlockCopy(acc, soi, jpg, 0, jlen);
                int rest = len - (eoi + 2);
                Buffer.BlockCopy(acc, eoi + 2, acc, 0, rest);
                len = rest;
                ShowJpeg(jpg);
            }
        }
    }

    private void ShowJpeg(byte[] jpg)
    {
        // 上一帧还在 UI 线程里没贴完就丢掉这一帧。原来的做法是无条件 BeginInvoke，
        // UI 一慢消息队列就堆满，主线程被贴图任务淹没，鼠标事件自然也没人处理了。
        if (Interlocked.CompareExchange(ref framePending, 1, 0) != 0) return;
        try
        {
            Bitmap bmp = new Bitmap(Image.FromStream(new MemoryStream(jpg)));
            try
            {
                BeginInvoke((Action)delegate
                {
                    try { ApplyFrame(bmp); } finally { Interlocked.Exchange(ref framePending, 0); }
                });
            }
            catch
            {
                bmp.Dispose();
                Interlocked.Exchange(ref framePending, 0);
            }
        }
        catch
        {
            Interlocked.Exchange(ref framePending, 0);
        }
    }

    private void ApplyFrame(Bitmap bmp)
    {
        frameCount++;
        lastFrameAt = DateTime.Now;
        if (frameCount % 20 == 1)
        {
            try { File.WriteAllText(System.IO.Path.Combine(Cfg.BtDir, "ui.log"), "frames=" + frameCount + " size=" + bmp.Width + "x" + bmp.Height + " at " + DateTime.Now.ToString("HH:mm:ss")); } catch { }
        }
        // 主窗口和投屏窗口共用同一张图：换图时只丢一次旧图，别把同一个对象 Dispose 两遍。
        Image old1 = mainVideo.Image;
        Image old2 = screenForm.video.Image;
        mainVideo.Image = bmp;
        screenForm.video.Image = bmp;
        if (old1 != null && !ReferenceEquals(old1, bmp)) old1.Dispose();
        if (old2 != null && !ReferenceEquals(old2, bmp) && !ReferenceEquals(old2, old1)) old2.Dispose();
        if (!mainVideo.Visible) mainVideo.Visible = true;
        if (noVideo.Visible) noVideo.Visible = false;
        if (!screenForm.video.Visible) screenForm.video.Visible = true;
        if (screenForm.overlay.Visible) screenForm.overlay.Visible = false;
    }

    private void TouchFrom(PictureBox box, string action, int mx, int my)
    {
        if (box.Image == null)
        {
            if (action == "UP") SendTouch("UP", 0, 0);
            return;
        }
        int iw = box.Image.Width;
        int ih = box.Image.Height;
        int cw = box.ClientSize.Width;
        int ch = box.ClientSize.Height;
        if (iw <= 0 || ih <= 0 || cw <= 0 || ch <= 0) return;

        // 1) 手机的内容在画面里实际占哪一块。MIRROR 模式下手机是竖的，宽高比 1128:2444，
        //    塞进 1280x720 只占高度、左右各留一条黑边。坐标不落在这块上，手机只会当成边缘。
        double px0 = 0, py0 = 0, pw = iw, ph = ih;
        if (phoneW > 0 && phoneH > 0)
        {
            double frameAspect = (double)iw / ih;
            double phoneAspect = (double)phoneW / phoneH;
            if (phoneAspect < frameAspect)
            {
                pw = ih * phoneAspect;
                px0 = (iw - pw) / 2.0;
            }
            else if (phoneAspect > frameAspect)
            {
                ph = iw / phoneAspect;
                py0 = (ih - ph) / 2.0;
            }
        }

        // 2) 整幅画面在控件里按 Zoom 等比居中。
        double scale = Math.Min((double)cw / iw, (double)ch / ih);
        double ox = (cw - iw * scale) / 2.0;
        double oy = (ch - ih * scale) / 2.0;

        // 3) 内容块在控件里的位置：鼠标落在这块之外就是黑边。
        double sx = ox + px0 * scale;
        double sy = oy + py0 * scale;
        double sw = pw * scale;
        double sh = ph * scale;

        if (mx < sx || my < sy || mx > sx + sw || my > sy + sh)
        {
            // 抬手必须送出去，按在黑边上也夹进内容里，否则编码器留下幽灵触点，触摸全废。
            if (action == "MOVE") return;
            mx = (int)Math.Round(Math.Max(sx, Math.Min(sx + sw, (double)mx)));
            my = (int)Math.Round(Math.Max(sy, Math.Min(sy + sh, (double)my)));
        }

        int vx = (int)(px0 + (mx - sx) / scale);
        int vy = (int)(py0 + (my - sy) / scale);

        // 4) 取整后可能差一像素落到黑边上，夹回内容块内部。
        int vxMax = (int)Math.Ceiling(px0 + pw) - 1;
        int vyMax = (int)Math.Ceiling(py0 + ph) - 1;
        vx = Math.Max((int)Math.Floor(px0), Math.Min(vxMax, vx));
        vy = Math.Max((int)Math.Floor(py0), Math.Min(vyMax, vy));

        SendTouch(action, vx, vy);
    }

    private void SendTouch(string action, int x, int y)
    {
        try
        {
            if (inputLink == null || !inputLink.Connected)
            {
                TcpClient c = new TcpClient();
                c.NoDelay = true;
                c.Connect(IPAddress.Loopback, 7801);
                inputLink = c;
                inputOut = new StreamWriter(c.GetStream(), Encoding.UTF8);
                inputOut.AutoFlush = true;
            }
            inputOut.WriteLine("touch\t" + action + "\t" + x + "\t" + y);
            touchCount++;
            if (touchCount % 10 == 1)
            {
                try { File.AppendAllText(System.IO.Path.Combine(Cfg.BtDir, "ui-touch.log"), "touch " + touchCount + " " + action + " " + x + "," + y + " at " + DateTime.Now.ToString("HH:mm:ss") + "\r\n"); } catch { }
            }
        }
        catch
        {
            inputLink = null;
            inputOut = null;
        }
    }

    private static byte[] Unhex(string text)
    {
        if (text.Length % 2 != 0) return null;
        byte[] data = new byte[text.Length / 2];
        for (int i = 0; i < data.Length; i++)
        {
            try { data[i] = Convert.ToByte(text.Substring(i * 2, 2), 16); } catch { return null; }
        }
        return data;
    }

    private static void RunHidden(string exe, string args, bool wait)
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process p = Process.Start(psi);
            if (wait && p != null) p.WaitForExit();
        }
        catch { }
    }

    private static void KillOld()
    {
        int self = Process.GetCurrentProcess().Id;
        foreach (string name in new string[] { "java", "LinkBridge", "ffmpeg", "HeadUnit", "HiCar车机测试" })
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    if (p.Id == self) continue;
                    try { p.Kill(); p.WaitForExit(2000); } catch { }
                }
            }
            catch { }
        }
    }

    private static void StartBle()
    {
        try
        {
            string pidFile = System.IO.Path.Combine(Cfg.BtDir, "ble.pid");
            if (File.Exists(pidFile))
            {
                int oldPid;
                if (int.TryParse(File.ReadAllText(pidFile).Trim(), out oldPid))
                {
                    try { Process.GetProcessById(oldPid).Kill(); } catch { }
                }
            }
        }
        catch { }

        string python = Cfg.Python;
        RunHidden(python, System.IO.Path.Combine(Cfg.BtDir, "ble_advertise.py"), false);
        Thread.Sleep(800);
    }

    public static void StartBackend()
    {
        KillOld();
        Thread.Sleep(1500);
        RunHidden(System.IO.Path.Combine(Cfg.BtDir, "LinkBridge.exe"), "7799 \"" + LogPath + "\"", false);
        StartBle();
        Thread.Sleep(2000);
        string rec = Cfg.ReceiverBat;
        string inner = "set JAVA_HOME=" + Cfg.JavaHome + "&& set PATH=" + Cfg.JavaHome + "\\bin;%PATH%&& \"" + rec + "\" \"" + Cfg.Identity + "\" " + Cfg.BtMac + " 7799 " + Cfg.CarIp + " " + Cfg.Pin + " > \"" + System.IO.Path.Combine(Cfg.BtDir, "receiver.out") + "\" 2>&1";
        RunHidden("cmd.exe", "/c \"" + inner + "\"", false);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string windowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public static void Main(string[] args)
    {
        // 单实例：桌面图标被重复双击时只把已有窗口拉出来，绝不重启后端。
        // 原来每启动一次都会走 StartBackend() -> KillOld()，把 java/LinkBridge/ffmpeg 一起杀掉，
        // 手机连接必然断，日志表现为 LinkBridge 报「远程主机强迫关闭」+ JVM DISCONNECTED。
        bool first;
        using (Mutex mutex = new Mutex(true, "Local\\OpenHCWindowsHeadUnit", out first))
        {
            if (!first)
            {
                ShowExisting();
                return;
            }
            StartBackend();
            HeadUnit form = new HeadUnit();
            InstallTray(form);
            Application.Run(form);
        }
    }

    private static void ShowExisting()
    {
        string[] titles = { Cfg.Title, "HiCar 投屏 · " + Cfg.Title };
        foreach (string title in titles)
        {
            IntPtr h = FindWindow(null, title);
            if (h == IntPtr.Zero) continue;
            ShowWindow(h, 9);   // SW_RESTORE
            ShowWindow(h, 5);   // SW_SHOW
            SetForegroundWindow(h);
        }
    }

    private static NotifyIcon trayIcon;

    /** 托盘常驻：关窗口后从托盘把窗口叫回来，或显式退出（退出会断开手机）。 */
    private static void InstallTray(Form main)
    {
        trayIcon = new NotifyIcon();
        trayIcon.Icon = SystemIcons.Application;
        trayIcon.Text = Cfg.Title;
        ContextMenuStrip menu = new ContextMenuStrip();
        menu.Items.Add("显示窗口", null, new EventHandler(delegate { main.Show(); main.Activate(); }));
        menu.Items.Add("退出（会断开手机）", null, new EventHandler(delegate
        {
            QuitRequested = true;
            Application.Exit();
        }));
        trayIcon.ContextMenuStrip = menu;
        trayIcon.Visible = true;
    }
}
