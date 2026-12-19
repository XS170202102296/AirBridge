using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace AirBridge;

/// <summary>DLNA 渲染器（电视/盒子/投影）。只用 AVTransport + RenderingControl。</summary>
public sealed class DlnaDevice
{
    public string Name = "";
    public string Host = "";
    public string Location = "";
    public string Udn = "";
    public string AvTransport = "";
    public string RenderingControl = "";
    public string Model = "";
    public string Manufacturer = "";

    public string Display => $"{Name}  ({Host})";

    const string AVT = "urn:schemas-upnp-org:service:AVTransport:1";
    const string RCS = "urn:schemas-upnp-org:service:RenderingControl:1";
    const string Flags = "01700000000000000000000000000000";

    static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        AllowAutoRedirect = true,
    })
    { Timeout = TimeSpan.FromSeconds(9) };

    static string Esc(string s) => s
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
        .Replace("\"", "&quot;").Replace("'", "&apos;");

    public static string Didl(string url, string title, string mime, string kind, long? size)
    {
        string klass = kind switch
        {
            "audio" => "object.item.audioItem.musicTrack",
            "image" => "object.item.imageItem.photo",
            _ => "object.item.videoItem",
        };
        string pn = "";
        if (kind == "image")
            pn = mime.Contains("png") ? ";DLNA.ORG_PN=PNG_LRG" : ";DLNA.ORG_PN=JPEG_LRG";
        string proto = $"http-get:*:{mime}:DLNA.ORG_OP=01;DLNA.ORG_CI=0{pn};DLNA.ORG_FLAGS={Flags}";
        string sizeAttr = size.HasValue && size.Value > 0 ? $" size=\"{size.Value}\"" : "";
        return "<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\" " +
               "xmlns:dc=\"http://purl.org/dc/elements/1.1/\" " +
               "xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\">" +
               "<item id=\"0\" parentID=\"-1\" restricted=\"1\">" +
               $"<dc:title>{Esc(title)}</dc:title>" +
               $"<upnp:class>{klass}</upnp:class>" +
               $"<res protocolInfo=\"{Esc(proto)}\"{sizeAttr}>{Esc(url)}</res>" +
               "</item></DIDL-Lite>";
    }

    async Task<XDocument> SoapAsync(string controlUrl, string service, string action,
                                     params (string Key, string Val)[] args)
    {
        if (string.IsNullOrEmpty(controlUrl))
            throw new InvalidOperationException("该设备没有提供对应的 UPnP 服务");

        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.Append("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" ");
        sb.Append("s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>");
        sb.Append($"<u:{action} xmlns:u=\"{service}\">");
        foreach (var (k, v) in args)
            sb.Append($"<{k}>{Esc(v)}</{k}>");
        sb.Append($"</u:{action}></s:Body></s:Envelope>");

        using var req = new HttpRequestMessage(HttpMethod.Post, controlUrl);
        req.Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/xml");
        req.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{service}#{action}\"");
        using var resp = await Http.SendAsync(req).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"{action} 失败 ({(int)resp.StatusCode}): {text.Substring(0, Math.Min(180, text.Length))}");
        try { return XDocument.Parse(text); } catch { return new XDocument(); }
    }

    static string Val(XDocument doc, string local)
    {
        var el = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == local);
        return el?.Value?.Trim() ?? "";
    }

    public async Task SetUriAsync(string url, string title, string mime, string kind, long? size)
    {
        await SoapAsync(AvTransport, AVT, "SetAVTransportURI",
            ("InstanceID", "0"),
            ("CurrentURI", url),
            ("CurrentURIMetaData", Didl(url, title, mime, kind, size))).ConfigureAwait(false);
        await Task.Delay(300).ConfigureAwait(false);
        await SoapAsync(AvTransport, AVT, "Play",
            ("InstanceID", "0"), ("Speed", "1")).ConfigureAwait(false);
    }

    public Task PlayAsync() => SoapAsync(AvTransport, AVT, "Play", ("InstanceID", "0"), ("Speed", "1"));
    public Task PauseAsync() => SoapAsync(AvTransport, AVT, "Pause", ("InstanceID", "0"));
    public Task StopAsync() => SoapAsync(AvTransport, AVT, "Stop", ("InstanceID", "0"));

    public Task SeekAsync(int seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return SoapAsync(AvTransport, AVT, "Seek",
            ("InstanceID", "0"), ("Unit", "REL_TIME"),
            ("Target", $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}"));
    }

    public async Task SetVolumeAsync(int v)
    {
        if (string.IsNullOrEmpty(RenderingControl)) return;
        await SoapAsync(RenderingControl, RCS, "SetVolume",
            ("InstanceID", "0"), ("Channel", "Master"),
            ("DesiredVolume", Math.Clamp(v, 0, 100).ToString())).ConfigureAwait(false);
    }

    public async Task<string> StateAsync()
    {
        try
        {
            var d = await SoapAsync(AvTransport, AVT, "GetTransportInfo",
                ("InstanceID", "0")).ConfigureAwait(false);
            return Val(d, "CurrentTransportState");
        }
        catch { return "UNKNOWN"; }
    }

    public async Task<(int Cur, int Dur)> PositionAsync()
    {
        try
        {
            var d = await SoapAsync(AvTransport, AVT, "GetPositionInfo",
                ("InstanceID", "0")).ConfigureAwait(false);
            return (ToSec(Val(d, "RelTime")), ToSec(Val(d, "TrackDuration")));
        }
        catch { return (0, 0); }
    }

    static int ToSec(string v)
    {
        var parts = v.Split(':');
        if (parts.Length < 3) return 0;
        return int.TryParse(parts[0], out var h) && int.TryParse(parts[1], out var m)
               && int.TryParse(parts[2], out var s) ? h * 3600 + m * 60 + s : 0;
    }

    // ---------------------------------------------------------------- 发现
    public static async Task<List<DlnaDevice>> DiscoverAsync(TimeSpan timeout,
                                                             Action<string> log = null)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
        sock.Bind(new IPEndPoint(IPAddress.Any, 0));

        try
        {
            var local = LocalIp();
            sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                IPAddress.Parse(local).GetAddressBytes());
        }
        catch { }

        var sts = new[]
        {
            "urn:schemas-upnp-org:device:MediaRenderer:1",
            "upnp:rootdevice",
        };

        for (int i = 0; i < 3; i++)
        {
            foreach (var st in sts)
            {
                var msg = "M-SEARCH * HTTP/1.1\r\n" +
                          "HOST: 239.255.255.250:1900\r\n" +
                          "MAN: \"ssdp:discover\"\r\n" +
                          "MX: 2\r\n" +
                          $"ST: {st}\r\n" +
                          "USER-AGENT: AirBridge/1.0 UPnP/1.1\r\n\r\n";
                var data = Encoding.ASCII.GetBytes(msg);
                try { sock.SendTo(data, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900)); }
                catch { }
            }
            await Task.Delay(120).ConfigureAwait(false);
        }

        var buffer = new byte[65535];
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            using var cts = new CancellationTokenSource(
                (int)Math.Max(50, (deadline - DateTime.UtcNow).TotalMilliseconds));
            try
            {
                var ep = (EndPoint)new IPEndPoint(IPAddress.Any, 0);
                var r = await sock.ReceiveFromAsync(new ArraySegment<byte>(buffer),
                    SocketFlags.None, ep, cts.Token).ConfigureAwait(false);
                var text = Encoding.ASCII.GetString(buffer, 0, r.ReceivedBytes);
                string loc = null;
                foreach (var line in text.Split('\n'))
                {
                    var idx = line.IndexOf(':');
                    if (idx <= 0) continue;
                    if (line[..idx].Trim().Equals("LOCATION", StringComparison.OrdinalIgnoreCase))
                        loc = line[(idx + 1)..].Trim();
                }
                if (!string.IsNullOrEmpty(loc) && !found.ContainsKey(loc))
                    found[loc] = ((IPEndPoint)r.RemoteEndPoint).Address.ToString();
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { break; }
        }

        var list = new List<DlnaDevice>();
        var seen = new HashSet<string>();
        var gate = new SemaphoreSlim(6);
        var tasks = found.Select(async kv =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                log?.Invoke($"解析 {kv.Value}");
                var dev = await ReadDescriptionAsync(kv.Key, kv.Value).ConfigureAwait(false);
                lock (list)
                {
                    if (dev != null && seen.Add(dev.Udn ?? dev.Host + dev.Name))
                        list.Add(dev);
                }
            }
            finally { gate.Release(); }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
        // 同一台机器可能通过多个 LOCATION 应答（不同网卡/端口），按 UDN 收敛；
        // 少数老设备不给 UDN，退化成 主机+名称。
        var uniq = list
            .GroupBy(d => string.IsNullOrEmpty(d.Udn) ? d.Host + "#" + d.Name : d.Udn,
                     StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.AvTransport.Length > 0).First())
            .OrderBy(TvScore)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return uniq;
    }

    /// <summary>
    /// 排序打分：把「像电视的」排前面。局域网里常见到电脑上的 WMP / 各种虚拟 DMR，
    /// 它们排在第一位会让用户第一眼就投错设备。
    /// </summary>
    static int TvScore(DlnaDevice d)
    {
        var n = (d.Name ?? "").ToLowerInvariant();
        var m = ((d.Model ?? "") + " " + (d.Manufacturer ?? "")).ToLowerInvariant();
        int v = 0;
        if (d.AvTransport.Length == 0) v += 200;
        if (n.Contains("电视")) v -= 100;
        if (n.Contains("tv") || n.Contains("大屏")) v -= 50;
        if (n.Contains("投屏")) v -= 20;
        if (m.Contains("windows media player")) v += 30;
        if (n.Contains("windows") || n.Contains("desktop") || n.Contains("-pc")) v += 20;
        if (m.Contains("android")) v -= 10;
        return v;
    }

    public static async Task<DlnaDevice> ReadDescriptionAsync(string location, string host)
    {
        try
        {
            var xml = await Http.GetStringAsync(location).ConfigureAwait(false);
            var doc = XDocument.Parse(xml);
            var baseUri = new Uri(location);

            foreach (var dev in doc.Descendants()
                         .Where(e => e.Name.LocalName == "device"))
            {
                var types = dev.Elements()
                    .Where(e => e.Name.LocalName == "deviceType")
                    .Select(e => e.Value);
                if (!types.Any(t => t.Contains("MediaRenderer"))) continue;

                string Get(string n) => dev.Elements()
                    .FirstOrDefault(e => e.Name.LocalName == n)?.Value?.Trim() ?? "";

                var svc = new Dictionary<string, string>();
                foreach (var s in dev.Descendants()
                             .Where(e => e.Name.LocalName == "service"))
                {
                    var st = s.Elements().FirstOrDefault(e => e.Name.LocalName == "serviceType")?.Value?.Trim();
                    var ctl = s.Elements().FirstOrDefault(e => e.Name.LocalName == "controlURL")?.Value?.Trim();
                    if (!string.IsNullOrEmpty(st) && !string.IsNullOrEmpty(ctl))
                        svc[st] = new Uri(baseUri, ctl).ToString();
                }

                return new DlnaDevice
                {
                    Name = Get("friendlyName").Length > 0 ? Get("friendlyName") : Get("modelName"),
                    Host = host,
                    Location = location,
                    Udn = Get("UDN"),
                    Model = Get("modelName"),
                    Manufacturer = Get("manufacturer"),
                    AvTransport = svc.GetValueOrDefault(
                        "urn:schemas-upnp-org:service:AVTransport:1", ""),
                    RenderingControl = svc.GetValueOrDefault(
                        "urn:schemas-upnp-org:service:RenderingControl:1", ""),
                };
            }
        }
        catch { }
        return null;
    }

    /// <summary>手动 IP：扫一遍常见的描述路径。</summary>
    public static async Task<DlnaDevice> ProbeHostAsync(string host, int? port = null)
    {
        var paths = new[]
        {
            "/description.xml", "/dmr.xml", "/upnp/description.xml",
            "/DeviceDescription.xml", "/rootDesc.xml", "/dd.xml",
        };
        // 8199 = 我们自己的电视端 APK，10888 = 小柚投屏，49152 = 多数电视中间件
        var ports = port.HasValue
            ? new[] { port.Value }
            : new[] { 49152, 8199, 10888, 9197, 8080, 80, 38400, 2870, 49153, 9080 };
        var tasks = new List<Task<DlnaDevice>>();
        foreach (var p in ports)
            foreach (var path in paths)
                tasks.Add(ReadDescriptionAsync($"http://{host}:{p}{path}", host));
        await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(4000)).ConfigureAwait(false);
        var all = tasks.Where(t => t.Status == TaskStatus.RanToCompletion)
                       .Select(t => t.Result).Where(d => d != null).ToList();
        return all.FirstOrDefault();
    }

    public static string LocalIp()
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect("223.5.5.5", 53);
            return ((IPEndPoint)s.LocalEndPoint).Address.ToString();
        }
        catch { return "127.0.0.1"; }
    }
}
