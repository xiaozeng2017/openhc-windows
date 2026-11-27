using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using InTheHand.Net;
using InTheHand.Net.Sockets;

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
public static class LinkBridge
{
    private static StreamWriter log;
    private static StreamWriter jvmOut;
    private static readonly object wlock = new object();

    private static readonly Dictionary<int, BluetoothListener> listeners = new Dictionary<int, BluetoothListener>();
    private static readonly Dictionary<int, BluetoothClient> clients = new Dictionary<int, BluetoothClient>();
    private static readonly Dictionary<int, NetworkStream> streams = new Dictionary<int, NetworkStream>();

    public static void Main(string[] args)
    {
        int port = args.Length > 0 ? int.Parse(args[0]) : 7799;
        string logPath = args.Length > 1 ? args[1] : System.IO.Path.Combine(Cfg.BtDir, "bridge.log");
        log = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8);
        Log("LINKBRIDGE START port=" + port);

        try
        {
            InTheHand.Net.Bluetooth.BluetoothRadio radio = InTheHand.Net.Bluetooth.BluetoothRadio.PrimaryRadio;
            if (radio != null)
            {
                radio.Mode = InTheHand.Net.Bluetooth.RadioMode.Discoverable;
                Log("RADIO DISCOVERABLE " + radio.LocalAddress);
            }
        }
        catch (Exception e) { Log("radio mode err " + e.Message); }

        TcpListener server = new TcpListener(IPAddress.Loopback, port);
        try
        {
            server.Start();
        }
        catch (Exception e)
        {
            Log("LISTEN FAIL port=" + port + " " + e.Message);
            return;
        }
        Log("LINKBRIDGE LISTEN " + port);

        // 热点改成常驻。君用那台盒子插上就一直广播 JYBOX-06，手机随时能在列表里看见；
        // 我们原来是等会话才起、40 秒连不上就拆，手机端根本搜不到这个网络。
        AppDomain.CurrentDomain.ProcessExit += delegate { try { StopHotspot(); } catch { } };
        Thread warm = new Thread(WarmHotspot);
        warm.IsBackground = true;
        warm.Name = "hotspot-warm";
        warm.Start();

        Thread input = new Thread(InputServer);
        input.IsBackground = true;
        input.Start();

        while (true)
        {
            TcpClient c = server.AcceptTcpClient();
            c.NoDelay = true;
            Log("JVM CONNECTED");
            jvmOut = new StreamWriter(c.GetStream(), Encoding.UTF8);
            jvmOut.AutoFlush = true;
            Thread t = new Thread(delegate () { Pump(c); });
            t.IsBackground = true;
            t.Name = "jvm-pump";
            t.Start();
        }
    }

    private static void InputServer()
    {
        try
        {
            TcpListener l = new TcpListener(IPAddress.Loopback, 7801);
            l.Start();
            Log("INPUT LISTEN 7801");
            while (true)
            {
                TcpClient c = l.AcceptTcpClient();
                Thread t = new Thread(delegate ()
                {
                    StreamReader r = new StreamReader(c.GetStream(), Encoding.UTF8);
                    while (true)
                    {
                        string line;
                        try { line = r.ReadLine(); } catch { break; }
                        if (line == null) break;
                        if (line.Length == 0) continue;
                        Send(line);
                    }
                });
                t.IsBackground = true;
                t.Start();
            }
        }
        catch (Exception e) { Log("input server err " + e.Message); }
    }

    private static void Pump(TcpClient c)
    {
        StreamReader reader = new StreamReader(c.GetStream(), Encoding.UTF8);
        while (true)
        {
            string line = null;
            try { line = reader.ReadLine(); } catch (Exception e) { Log("read err " + e.Message); }
            if (line == null) { Log("JVM DISCONNECTED"); return; }
            if (line.Length == 0) continue;
            try { Handle(line); } catch (Exception e) { Log("handle err " + e.GetType().Name + ": " + e.Message); }
        }
    }

    private static void Handle(string line)
    {
        string[] p = line.Split('\t');
        switch (p[0])
        {
            case "rfcomm_listen":
                {
                    int id = int.Parse(p[1]);
                    Guid uuid = Guid.Parse(p[2]);
                    int acceptId = int.Parse(p[3]);
                    bool needChannel = p.Length > 4 && p[4].Equals("true", StringComparison.OrdinalIgnoreCase);
                    Thread t = new Thread(delegate () { ListenLoop(id, uuid, acceptId, needChannel); });
                    t.IsBackground = true;
                    t.Start();
                    break;
                }
            case "rfcomm_write":
                {
                    int id = int.Parse(p[1]);
                    byte[] bytes = Unhex(p[2]);
                    NetworkStream s = streams.ContainsKey(id) ? streams[id] : null;
                    if (s == null) { Log("write to unknown " + id); break; }
                    s.Write(bytes, 0, bytes.Length);
                    s.Flush();
                    break;
                }
            case "rfcomm_close":
                {
                    int id = int.Parse(p[1]);
                    CloseOne(id);
                    break;
                }
            case "wifi_start":
                {
                    int id = int.Parse(p[1]);
                    Thread t = new Thread(delegate () { StartHotspot(id); });
                    t.IsBackground = true;
                    t.Start();
                    break;
                }
            case "wifi_stop":
                {
                    // 热点常驻：不再随会话关掉。关掉之后手机在 Wi-Fi 列表里搜不到这个热点，
                    // 只能干等下一次 40 秒窗口——20:21 那次就是这么失败的。
                    Log("WIFI KEEP 热点常驻，不随会话关闭");
                    break;
                }
            case "qr":
                {
                    File.WriteAllText(System.IO.Path.Combine(Cfg.BtDir, "qr.txt"), p[1] + "\n" + (p.Length > 2 ? p[2] : ""));
                    Log("QR " + p[1]);
                    MakeQr();
                    break;
                }
            case "video":
                ForwardVideo(p.Length > 1 ? p[1] : "");
                break;
            case "video_start":
                Log("VIDEO START " + (p.Length > 1 ? p[1] : "?") + "x" + (p.Length > 2 ? p[2] : "?"));
                break;
            case "ended":
                Log("SESSION ENDED " + (p.Length > 1 ? p[1] : ""));
                break;
            case "log":
                Log("JVM " + (p.Length > 1 ? p[1] : ""));
                break;
            default:
                Log("UNKNOWN " + p[0]);
                break;
        }
    }

    private static void ListenLoop(int id, Guid uuid, int acceptId, bool needChannel)
    {
        try
        {
            BluetoothListener l = new BluetoothListener(uuid);
            l.Start();
            int channel = l.LocalEndPoint.Port;
            listeners[id] = l;
            Log("RFCOMM LISTEN id=" + id + " uuid=" + uuid + " channel=" + channel);
            Send("rfc_listening\t" + id + "\t" + channel);
            BluetoothClient c = l.AcceptBluetoothClient();
            clients[acceptId] = c;
            NetworkStream s = c.GetStream();
            streams[acceptId] = s;
            Log("RFCOMM ACCEPT " + acceptId + " <- " + c.RemoteEndPoint.Address);
            Send("rfc_accepted\t" + acceptId + "\t" + c.RemoteEndPoint.Address.ToString());
            byte[] buf = new byte[4096];
            while (true)
            {
                int n = s.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                Send("rfc_data\t" + acceptId + "\t" + Hex(buf, n));
            }
            Send("rfc_closed\t" + acceptId);
            Log("RFCOMM CLOSED " + acceptId);
        }
        catch (Exception e)
        {
            Log("RFCOMM ERROR id=" + id + " " + e.GetType().Name + ": " + e.Message);
            Send("rfc_error\t" + id + "\t" + e.Message.Replace('\t', ' ').Replace('\n', ' '));
        }
    }

    private static void CloseOne(int id)
    {
        try
        {
            if (streams.ContainsKey(id)) { streams[id].Close(); streams.Remove(id); }
            if (clients.ContainsKey(id)) { clients[id].Close(); clients.Remove(id); }
            if (listeners.ContainsKey(id)) { listeners[id].Stop(); listeners.Remove(id); Log("LISTENER STOP " + id); }
        }
        catch (Exception e) { Log("close err " + e.Message); }
    }

    private static TcpClient uiClient;
    private static StreamWriter uiOut;

    // 视频帧走独立线程。Pump 是单线程 ReadLine→Handle，写 7800 一旦被 UI 侧拖慢，
    // 就会把 7799 整条链路堵死——表现就是画面停在某帧、同时触摸也没反应。
    // 这里改成"丢帧不阻塞"：队列满 8 帧就丢新的这一帧，绝不在这里等。
    private static readonly BlockingCollection<string> videoQueue =
        new BlockingCollection<string>(new ConcurrentQueue<string>(), 8);
    private static Thread videoWorker;
    private static long videoDropped;
    private static long videoWritten;

    private static void ForwardVideo(string hexText)
    {
        if (videoWorker == null)
        {
            lock (wlock)
            {
                if (videoWorker == null)
                {
                    videoWorker = new Thread(VideoPump);
                    videoWorker.IsBackground = true;
                    videoWorker.Name = "video-forward";
                    videoWorker.Start();
                }
            }
        }
        if (!videoQueue.TryAdd(hexText))
        {
            long n = Interlocked.Increment(ref videoDropped);
            if (n % 30 == 1) Log("VIDEO DROP total=" + n + " written=" + Interlocked.Read(ref videoWritten));
        }
    }

    private static void VideoPump()
    {
        foreach (string hexText in videoQueue.GetConsumingEnumerable())
        {
            if (uiClient == null || !uiClient.Connected)
            {
                try
                {
                    TcpClient c = new TcpClient();
                    c.NoDelay = true;
                    c.Connect(IPAddress.Loopback, 7800);
                    uiClient = c;
                    uiOut = new StreamWriter(c.GetStream(), Encoding.UTF8);
                    uiOut.AutoFlush = true;
                    Log("UI FRAME LINK CONNECTED");
                }
                catch
                {
                    uiClient = null;
                    uiOut = null;
                    continue;
                }
            }
            try
            {
                uiOut.WriteLine("video\t" + hexText);
                Interlocked.Increment(ref videoWritten);
            }
            catch
            {
                uiClient = null;
                uiOut = null;
            }
        }
    }

    private static void MakeQr()
    {
        try
        {
            string py = Cfg.Python;
            if (!File.Exists(py)) { Log("python missing, skip qr image"); return; }
            ProcessStartInfo psi = new ProcessStartInfo(py, System.IO.Path.Combine(Cfg.BtDir, "make_qr.py"));
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.EnvironmentVariables["PYTHONPATH"] = Cfg.Get("pyPath", "");
            Process p = Process.Start(psi);
            string output = p.StandardOutput.ReadToEnd();
            string error = p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            Log("qr image " + (string.IsNullOrEmpty(error) ? output.Trim() : error.Trim().Replace('\n', '|')));
        }
        catch (Exception e) { Log("qr image failed " + e.Message); }
    }

    private static void StartHotspot(int id)
    {
        try
        {
            // 常驻热点已经在广播时不要重新 configure：重配 AP 会把已连上的手机踢掉。
            if (HasAddress("192.168.137.1")) Log("HOTSPOT REUSE 已在运行");
            else RunPs(System.IO.Path.Combine(Cfg.BtDir, "hotspot_2g.ps1"), 40000);
            // 热点进程返回不代表网卡已经有地址：192.168.137.1 要过一两秒才挂上去。
            // 不等这一下，JVM 那边立刻 bind 就是 Cannot assign requested address，会话会直接结束。
            DateTime deadline = DateTime.Now.AddSeconds(15);
            while (DateTime.Now < deadline && !HasAddress("192.168.137.1"))
            {
                Thread.Sleep(250);
            }
            // 地址挂上去之后，ICS 的网卡栈还要几秒才真的能 bind：实测地址已可见时 Java 立刻绑仍报
            // Cannot assign requested address。这里给足缓冲再通知上层。
            Thread.Sleep(5000);
            string bssid = FindBssid();
            // 频率必须跟真实 AP 对上：手机拿这个值去挑信道。以前这里写死 2437，
            // 热点一换到 5G 就变成"我明明在 5G，却告诉手机我在信道 6"。
            int freq = DetectApFrequency(bssid);
            if (freq <= 0) freq = 5180;
            Log("HOTSPOT ADDRESS " + (HasAddress("192.168.137.1") ? "ok" : "missing") + " freq=" + freq);
            Send("wifi_ready\t" + id + "\t" + Cfg.CarIp + "\t" + Cfg.Ssid + "\t" + bssid + "\t" + Cfg.Pass + "\t" + freq);
            Log("WIFI READY bssid=" + bssid);
        }
        catch (Exception e)
        {
            Log("WIFI ERROR " + e.Message);
            Send("wifi_error\t" + id + "\t" + e.Message.Replace('\t', ' ').Replace('\n', ' '));
        }
    }

    private static void StopHotspot()
    {
        try { RunPs(System.IO.Path.Combine(Cfg.BtDir, "hotspot_off.ps1"), 15000); } catch (Exception e) { Log("hotspot off err " + e.Message); }
        Log("WIFI STOPPED");
    }

    /** 启动时先把热点挂上，不等会话。失败了也不影响后面按会话再起一次。 */
    private static void WarmHotspot()
    {
        try
        {
            if (HasAddress("192.168.137.1")) { Log("HOTSPOT ALREADY UP"); return; }
            RunPs(System.IO.Path.Combine(Cfg.BtDir, "hotspot_2g.ps1"), 40000);
            DateTime deadline = DateTime.Now.AddSeconds(15);
            while (DateTime.Now < deadline && !HasAddress("192.168.137.1")) Thread.Sleep(250);
            Log("HOTSPOT WARM " + (HasAddress("192.168.137.1") ? "ok" : "missing"));
        }
        catch (Exception e) { Log("HOTSPOT WARM ERR " + e.Message); }
    }

    private static bool HasAddress(string ip)
    {
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address != null && ua.Address.ToString() == ip) return true;
                }
            }
        }
        catch { }
        return false;
    }

    /** 从本机扫描结果里找自家 AP 的信道，换算成 MHz。找不到返回 0（调用方用默认值）。 */
    private static int DetectApFrequency(string bssid)
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(
                @"C:\Windows\System32\netsh.exe", "wlan show networks mode=bssid");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            Process p = Process.Start(psi);
            string text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            string[] lines = text.Split('\n');
            int at = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].IndexOf(bssid, StringComparison.OrdinalIgnoreCase) >= 0) { at = i; break; }
            }
            if (at < 0) return 0;
            bool five = false;
            int channel = 0;
            // 只认冒号右边的内容，不理标签是 "Band" 还是 "频段"。
            for (int i = at; i < Math.Min(lines.Length, at + 10); i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon < 0) continue;
                string value = lines[i].Substring(colon + 1).Trim();
                if (value.IndexOf("GHz", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    five = value.StartsWith("5");
                    continue;
                }
                int n;
                if (int.TryParse(value, out n) && n >= 1 && n <= 200) channel = n;
            }
            if (channel <= 0) return 0;
            return five ? 5000 + 5 * channel : (channel == 14 ? 2484 : 2407 + 5 * channel);
        }
        catch { return 0; }
    }

    private static string FindBssid()
    {
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (!ni.Name.Contains("本地连接") && !ni.Name.Contains("Local Area")) continue;
                PhysicalAddress pa = ni.GetPhysicalAddress();
                if (pa == null) continue;
                byte[] b = pa.GetAddressBytes();
                if (b.Length != 6) continue;
                if (!ni.Name.Contains("*")) continue;
                return string.Format("{0:x2}:{1:x2}:{2:x2}:{3:x2}:{4:x2}:{5:x2}", b[0], b[1], b[2], b[3], b[4], b[5]);
            }
        }
        catch { }
        return "de:b3:2f:45:42:13";
    }

    private static void RunPs(string script, int timeoutMs)
    {
        ProcessStartInfo psi = new ProcessStartInfo(
            @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe",
            "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File " + script);
        psi.EnvironmentVariables["HICAR_SSID"] = Cfg.Ssid;
        psi.EnvironmentVariables["HICAR_PASS"] = Cfg.Pass;
        psi.EnvironmentVariables["HICAR_PYTHON"] = Cfg.Python;
        psi.EnvironmentVariables["HICAR_PYPATH"] = Cfg.Get("pyPath", "");
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        Process p = Process.Start(psi);
        string output = p.StandardOutput.ReadToEnd();
        string error = p.StandardError.ReadToEnd();
        p.WaitForExit(timeoutMs);
        if (!string.IsNullOrEmpty(output)) Log("ps out: " + output.Trim().Replace('\n', '|').Substring(0, Math.Min(180, output.Trim().Replace('\n', '|').Length)));
        if (!string.IsNullOrEmpty(error)) Log("ps err: " + error.Trim().Replace('\n', '|').Substring(0, Math.Min(180, error.Trim().Replace('\n', '|').Length)));
    }

    private static void Send(string line)
    {
        lock (wlock)
        {
            try { jvmOut.WriteLine(line); jvmOut.Flush(); }
            catch (Exception e) { Log("send err " + e.Message); }
        }
    }

    public static void Log(string message)
    {
        try
        {
            // 多线程共用一个 StreamWriter：加锁，避免视频线程和 RFCOMM 线程把行搅在一起。
            lock (wlock)
            {
                log.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message);
                log.Flush();
            }
        }
        catch { }
    }

    private static string Hex(byte[] b, int n)
    {
        StringBuilder sb = new StringBuilder(n * 2);
        for (int i = 0; i < n; i++) sb.Append(((byte)b[i]).ToString("X2"));
        return sb.ToString();
    }

    private static byte[] Unhex(string text)
    {
        byte[] data = new byte[text.Length / 2];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = Convert.ToByte(text.Substring(i * 2, 2), 16);
        }
        return data;
    }
}
