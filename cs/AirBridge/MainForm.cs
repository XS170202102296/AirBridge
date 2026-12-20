using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AirBridge;

public sealed class MainForm : Form
{
    sealed class Entry
    {
        public bool IsUrl;
        public string Path = "", Url = "", Title = "", Kind = "video";
        public string Mime = "";
        public string Plan = "待判断";
        public string Note = "";
        public string Spec = "";
        public long Size;
        public int Duration;
    }

    readonly List<Entry> _list = new();
    MediaServer _server;
    DlnaDevice _device;
    string _ip;
    int _index = -1;
    bool _playing, _scrub, _seekMode;
    DateTime _castAt, _pausedAt;
    int _missPolls;
    int _volume = 40;
    System.Windows.Forms.Timer _uiTimer, _posTimer;
    CancellationTokenSource _slideCts;
    readonly string[] _startupFiles = Array.Empty<string>();
    bool _autoPlay, _autoMirror;
    string _forceHost;

    ComboBox _devBox;
    FieldFrame _devFrame;
    Label _devHint;
    Label _devState, _now, _time, _status, _mem, _ff, _volLabel, _count;
    Label _modeTip, _mirrorStats, _libraryTip;
    ListView _lv;
    SlimBar _pos, _vol;
    FlatButton _btnPlay, _btnRefresh;
    TextBox _url;
    QualityOption _radAuto, _rad30, _radLow, _radHigh;
    Label _qualTip;
    CheckBox _chkSeek;

    public MainForm(string[] args = null)
    {
        Media.Locate();
        _ip = DlnaDevice.LocalIp();
        _server = StartServer();

        var files = new List<string>();
        foreach (var a in args ?? Array.Empty<string>())
        {
            if (a.StartsWith("--"))
            {
                if (a == "--play") _autoPlay = true;
                if (a == "--mirror") _autoMirror = true;
                if (a.StartsWith("--to=")) _forceHost = a.Substring(5);
                continue;
            }
            if (File.Exists(a)) files.Add(a);
        }
        _startupFiles = files.ToArray();

        Text = "AirBridge 轻投";
        BackColor = T.Bg;
        Font = T.F(9);
        ClientSize = new Size(1200, 820);
        MinimumSize = new Size(1060, 820);
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;
        AllowDrop = true;
        KeyPreview = true;

        LoadPreferences();
        BuildUi();
        Load += async (_, _) =>
        {
            SetStatus($"服务已启动  http://{_ip}:{_server.Port}");
            await DiscoverAsync();
            if (!string.IsNullOrEmpty(_forceHost))
            {
                // 手动指定地址：跳过发现，直接投（电视不响应 SSDP 时的退路，也方便自测）
                _device = new DlnaDevice { Name = "手动地址", Host = _forceHost };
                _devState.Text = _forceHost;
                _devHint.Text = "手动地址 " + _forceHost;
                _devHint.Visible = true;
            }
            ActiveControl = _lv;
            if (_startupFiles.Length > 0)
            {
                AddPaths(_startupFiles);
                if (_autoPlay && _list.Count > 0) await CastAsync(0);
            }
            if (_autoMirror) await ToggleMirrorAsync();
        };
        FormClosing += (_, _) =>
        {
            SavePreferences();
            try { if (_liveItem?.Pipe != null) _liveItem.Pipe.Kill(true); } catch { }
            try { _rtp?.Dispose(); } catch { }
            try { _server.Dispose(); } catch { }
        };

        _uiTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _uiTimer.Tick += (_, _) => UpdateStats();
        _uiTimer.Start();

        _posTimer = new System.Windows.Forms.Timer { Interval = 2500 };
        _posTimer.Tick += async (_, _) => await PollPositionAsync();
    }

    MediaServer StartServer()
    {
        foreach (var p in new[] { 18923, 18924, 18925, 18926, 28888, 0 })
        {
            try { return new MediaServer(p); } catch { }
        }
        throw new InvalidOperationException("无法启动本地服务");
    }

    // ---------------------------------------------------------------- 界面
    Panel _header, _body, _strip;
    Card _left, _ctlCard, _urlCard, _connection;
    Control[] _compat, _qualityOptions, _listTools;
    Label _urlLab, _hint;
    FlowLayoutPanel _row;
    FlatButton _btnCast, _btnClip, _btnTv, _btnMirror, _btnMode, _btnHelp;
    CheckBox _chkAudio;
    MediaItem _liveItem;
    bool _mirroring, _mirrorBusy, _discovering;
    MirrorEngine _rtp;              // 低延迟通道
    bool _lowLatency = true;        // 默认走 RTP，电视没装应用时再切兼容
    string _savedQuality = "flow";
    bool _savedAudio = true, _savedSeek;

    void BuildUi()
    {
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        Label Lab(string text, float size = 9, bool bold = false) => new()
        {
            Text = text, Font = T.F(size, bold), ForeColor = bold ? T.Text : T.Muted,
            AutoSize = true, BackColor = T.Card
        };

        _header = new Panel { BackColor = T.Card };
        _header.Paint += (_, e) =>
        {
            using var pen = new Pen(T.Border);
            e.Graphics.DrawLine(pen, 0, _header.Height - 1, _header.Width - 1, _header.Height - 1);
        };
        Controls.Add(_header);
        _header.Controls.Add(new BrandMark { Location = new Point(24, 18) });
        var brand = Lab("AirBridge", 16, true); brand.Location = new Point(76, 12);
        var slogan = Lab("轻投  /  让老电视也能流畅接住电脑画面", 8.8f); slogan.Location = new Point(78, 43);
        var versionPill = new StatusPill
        {
            Text = "2.5", ForeColor = T.Primary, Width = 46, Height = 22,
            Location = new Point(brand.Left + TextRenderer.MeasureText(brand.Text, brand.Font).Width + 16, 17)
        };
        _header.Controls.AddRange(new Control[] { brand, slogan, versionPill });
        versionPill.BringToFront();
        _btnTv = new FlatButton("电视端安装", false, 96) { Height = 34 };
        _btnTv.Click += (_, _) => ShowTvApk();
        _btnHelp = new FlatButton("使用指南", true, 92) { Height = 34 };
        _btnHelp.Click += (_, _) => ShowHelp();
        _header.Controls.AddRange(new Control[] { _btnTv, _btnHelp });

        _body = new Panel { BackColor = T.Bg };
        Controls.Add(_body);
        _connection = new Card();
        _body.Controls.Add(_connection);
        var step1 = Lab("01  连接电视", 9.5f, true); step1.Location = new Point(20, 14);
        _connection.Controls.Add(step1);
        _devState = new StatusPill { Text = "未连接", ForeColor = T.Warn, Width = 76, Location = new Point(112, 12) };
        _devFrame = new FieldFrame { Location = new Point(20, 44), Size = new Size(310, 34) };
        _devBox = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Font = T.F(9.5f), IntegralHeight = false,
            FlatStyle = FlatStyle.Flat, BackColor = Color.White, DropDownWidth = 380,
            Location = new Point(8, 4), Size = new Size(292, 26), AccessibleName = "接收设备"
        };
        _devBox.SelectedIndexChanged += (_, _) => OnPickDevice();
        _devHint = new Label
        {
            Text = "正在搜索局域网里的电视…", Font = T.F(9), ForeColor = T.Muted,
            BackColor = Color.White, AutoSize = false, AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft, Location = new Point(10, 6),
            Size = new Size(272, 22), Cursor = Cursors.Hand
        };
        _devHint.Click += (_, _) => { _devBox.Focus(); _devBox.DroppedDown = true; };
        _devFrame.Controls.AddRange(new Control[] { _devBox, _devHint });
        _devHint.BringToFront();
        _btnRefresh = new FlatButton("刷新设备", false, 88) { Location = new Point(340, 44) };
        _btnRefresh.Click += async (_, _) => await DiscoverAsync();
        var btnIp = new FlatButton("输入 IP", false, 80) { Location = new Point(436, 44) };
        btnIp.Click += (_, _) => AskIp();
        var connectionTip = Lab("电视与电脑连接同一路由器；找不到设备时可手动输入电视 IP", 8.2f);
        connectionTip.Location = new Point(20, 82);
        _connection.Controls.AddRange(new Control[] { _devState, _devFrame, _btnRefresh, btnIp, connectionTip });
        var step2 = Lab("02  开始镜像", 9.5f, true); step2.Name = "mirrorCaption";
        var modeCaption = Lab("投屏通道", 8.2f); modeCaption.Name = "modeCaption";
        _btnMode = new FlatButton(_lowLatency ? "低延迟通道" : "兼容通道", false, 112) { Height = 36 };
        _btnMode.Click += (_, _) => ToggleMode();
        _btnMirror = new FlatButton("开始镜像", true, 132) { Height = 40, Font = T.F(9.5f, true) };
        _btnMirror.Click += async (_, _) => await ToggleMirrorAsync();
        _modeTip = new Label
        {
            Text = _lowLatency ? "AirBridge TV · 推荐" : "电视自带 DLNA · 2–4 秒",
            Font = T.F(8.2f), ForeColor = _lowLatency ? T.Ok : T.Muted,
            AutoSize = false, BackColor = T.Card, TextAlign = ContentAlignment.MiddleCenter, Height = 18
        };
        _connection.Controls.AddRange(new Control[] { step2, modeCaption, _btnMode, _btnMirror, _modeTip });

        _left = new Card();
        _body.Controls.Add(_left);
        var libraryTitle = Lab("媒体投屏", 12, true); libraryTitle.Location = new Point(20, 18);
        _count = new StatusPill { Text = "0 项", ForeColor = T.Muted, Width = 52, Height = 22, Location = new Point(112, 18) };
        _libraryTip = Lab("视频、音乐、图片 · 双击列表即可投到电视", 8.5f);
        _libraryTip.Location = new Point(21, 48);
        _left.Controls.AddRange(new Control[] { libraryTitle, _count, _libraryTip });
        var bAdd = new FlatButton("添加文件", true, 92) { Location = new Point(20, 76) };
        bAdd.Click += (_, _) => AddFiles();
        var bFolder = new FlatButton("添加文件夹", false, 100) { Location = new Point(120, 76) };
        bFolder.Click += (_, _) => AddFolder();
        var bDel = new FlatButton("移除", false, 68);
        bDel.Click += (_, _) => RemoveSelected();
        var bClear = new FlatButton("清空", false, 68);
        bClear.Click += (_, _) => ClearList();
        _listTools = new Control[] { bDel, bClear };
        _left.Controls.AddRange(new Control[] { bAdd, bFolder, bDel, bClear });

        _lv = new ListView
        {
            View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false,
            BorderStyle = BorderStyle.None, HeaderStyle = ColumnHeaderStyle.Nonclickable,
            Font = T.F(9), BackColor = T.Card, ForeColor = T.Text, ShowItemToolTips = true
        };
        _lv.Columns.Add("名称", 280);
        _lv.Columns.Add("规格", 124);
        _lv.Columns.Add("类型", 50, HorizontalAlignment.Center);
        _lv.Columns.Add("时长", 62, HorizontalAlignment.Center);
        _lv.Columns.Add("大小", 82, HorizontalAlignment.Right);
        _lv.Columns.Add("投放方式", 74);
        _lv.DoubleClick += async (_, _) =>
        {
            if (_lv.SelectedIndices.Count > 0) await CastAsync(_lv.SelectedIndices[0]);
        };
        _lv.SelectedIndexChanged += (_, _) => UpdateListButtons();
        _lv.MouseUp += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            var item = _lv.GetItemAt(e.X, e.Y);
            if (item != null) { item.Selected = true; item.Focused = true; }
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("投屏播放", null, async (_, _) =>
        {
            if (_lv.SelectedIndices.Count > 0) await CastAsync(_lv.SelectedIndices[0]);
        });
        menu.Items.Add("打开所在文件夹", null, (_, _) => OpenSelectedFolder());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("从列表移除", null, (_, _) => RemoveSelected());
        _lv.ContextMenuStrip = menu;
        _left.Controls.Add(_lv);
        _hint = new Label
        {
            Text = "把媒体文件拖到这里\r\n\r\n支持 MP4 · MKV · AVI · MP3 · FLAC · JPG\r\n也可以点击上方「添加文件」",
            Font = T.F(9), ForeColor = T.Muted, TextAlign = ContentAlignment.MiddleCenter,
            BackColor = T.Card, AutoSize = false
        };
        _left.Controls.Add(_hint);
        _hint.BringToFront();

        _ctlCard = new Card();
        _body.Controls.Add(_ctlCard);
        var playing = Lab("正在播放", 9.5f, true); playing.Location = new Point(18, 14);
        _now = new Label
        {
            Text = "还没有正在播放的内容", Font = T.F(10, true), ForeColor = T.Text,
            AutoEllipsis = true, BackColor = T.Card, Location = new Point(18, 38), Height = 24
        };
        _time = new Label
        {
            Text = "0:00 / 0:00", Font = T.F(8.2f), ForeColor = T.Muted, AutoSize = false,
            TextAlign = ContentAlignment.MiddleRight, Height = 16, BackColor = T.Card
        };
        _ctlCard.Controls.AddRange(new Control[] { playing, _now, _time });
        _pos = new SlimBar();
        _pos.MouseDown += (_, _) => _scrub = true;
        _pos.Released += async (_, _) =>
        {
            _scrub = false;
            if (_device == null) return;
            try
            {
                await _device.SeekAsync(_pos.Value);
                _castAt = DateTime.Now.AddSeconds(-_pos.Value);
                if (_pausedAt != default) _pausedAt = DateTime.Now;
            }
            catch { SetStatus("当前内容不支持拖动进度"); }
        };
        _ctlCard.Controls.Add(_pos);
        _row = new FlowLayoutPanel { WrapContents = false, BackColor = T.Card, Margin = Padding.Empty };
        var bPrev = new FlatButton("上一个", false, 64) { Margin = new Padding(0, 0, 6, 0) };
        bPrev.Click += async (_, _) => await CastAsync((_index - 1 + Math.Max(1, _list.Count)) % Math.Max(1, _list.Count));
        _btnPlay = new FlatButton("播放 / 暂停", true, 100) { Margin = new Padding(0, 0, 6, 0) };
        _btnPlay.Click += async (_, _) => await TogglePlayAsync();
        var bNext = new FlatButton("下一个", false, 64) { Margin = new Padding(0, 0, 6, 0) };
        bNext.Click += async (_, _) => await CastAsync((_index + 1) % Math.Max(1, _list.Count));
        var bStop = new FlatButton("停止", false, 60) { Margin = Padding.Empty };
        bStop.Click += async (_, _) => await StopAsync();
        _row.Controls.AddRange(new Control[] { bPrev, _btnPlay, bNext, bStop });
        _ctlCard.Controls.Add(_row);
        var volCap = Lab("电视音量", 8.2f); volCap.Location = new Point(18, 152);
        _vol = new SlimBar { Maximum = 100, Value = _volume };
        _volLabel = new Label
        {
            Text = _volume.ToString(), Font = T.F(8.5f, true), ForeColor = T.Text,
            AutoSize = false, TextAlign = ContentAlignment.MiddleRight, Height = 20, Width = 30, BackColor = T.Card
        };
        _vol.ValueChanged += (_, _) => _volLabel.Text = _vol.Value.ToString();
        _vol.Released += async (_, _) =>
        {
            _volume = _vol.Value;
            SavePreferences();
            if (_device == null) return;
            try { await _device.SetVolumeAsync(_volume); SetStatus($"电视音量已调整为 {_volume}"); }
            catch { SetStatus("音量调整失败，请检查设备连接"); }
        };
        _mirrorStats = new Label
        {
            Text = "镜像未启动 · 静态画面不占用持续采集资源", Font = T.F(8), ForeColor = T.Muted,
            AutoSize = false, AutoEllipsis = true, BackColor = T.Card, Height = 18
        };
        _ctlCard.Controls.AddRange(new Control[] { volCap, _vol, _volLabel, _mirrorStats });

        _urlCard = new Card();
        _body.Controls.Add(_urlCard);
        var qualityTitle = Lab("镜像设置", 9.5f, true); qualityTitle.Location = new Point(18, 14);
        _urlCard.Controls.Add(qualityTitle);
        _radAuto = new QualityOption { Title = "流畅", Detail = "540p·60fps", Checked = true };
        _rad30 = new QualityOption { Title = "清晰", Detail = "720p·45fps" };
        _radLow = new QualityOption { Title = "低延迟", Detail = "720p·30fps" };
        _radHigh = new QualityOption { Title = "实验", Detail = "1080p·30fps" };
        _qualityOptions = new Control[] { _radAuto, _rad30, _radLow, _radHigh };
        _urlCard.Controls.AddRange(_qualityOptions);
        switch (_savedQuality)
        {
            case "hp": _rad30.Checked = true; break;
            case "ll": _radLow.Checked = true; break;
            case "high": _radHigh.Checked = true; break;
            default: _radAuto.Checked = true; break;
        }
        _qualTip = new Label
        {
            Text = ScreenCast.ProfileText(Quality()), Font = T.F(8), ForeColor = T.Muted,
            AutoSize = false, AutoEllipsis = true, BackColor = T.Card, Height = 18
        };
        _urlCard.Controls.Add(_qualTip);
        foreach (var r in new QualityOption[] { _radAuto, _rad30, _radLow, _radHigh })
            r.CheckedChanged += (_, _) =>
            {
                if (!r.Checked) return;
                _qualTip.Text = ScreenCast.ProfileText(Quality());
                SavePreferences();
                if (!_mirroring && _status != null) SetStatus($"已选择{r.Title}画质 · {ScreenCast.ProfileText(Quality())}");
            };
        _chkAudio = new CheckBox
        {
            Text = "同步系统声音", Font = T.F(8.5f), AutoSize = true, Checked = _savedAudio,
            BackColor = T.Card, ForeColor = T.Text, Enabled = _lowLatency
        };
        new ToolTip().SetToolTip(_chkAudio, "把电脑正在播放的声音一起投到电视，不是采集麦克风。\n仅低延迟通道支持，PCM 约 1.5 Mbps。");
        _chkSeek = new CheckBox
        {
            Text = "媒体先转码（可拖动）", Font = T.F(8.5f), AutoSize = true, Checked = _savedSeek,
            BackColor = T.Card, ForeColor = T.Text
        };
        _chkAudio.CheckedChanged += (_, _) => SavePreferences();
        _chkSeek.CheckedChanged += (_, _) => SavePreferences();
        _urlCard.Controls.AddRange(new Control[] { _chkAudio, _chkSeek });
        var urlCaption = Lab("网页 / 直链投屏", 9, true); urlCaption.Name = "urlCaption";
        _url = new TextBox
        {
            Font = T.F(9), BorderStyle = BorderStyle.FixedSingle,
            PlaceholderText = "粘贴 http(s) 视频或图片地址"
        };
        _url.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await CastUrlAsync(); }
        };
        _btnCast = new FlatButton("投屏", true, 64) { Height = 30 };
        _btnCast.Click += async (_, _) => await CastUrlAsync();
        _btnClip = new FlatButton("粘贴", false, 60) { Height = 30 };
        _btnClip.Click += (_, _) => FromClipboard();
        var sub = Lab("MP4 / m3u8 / 图片 · m3u8 自动中继为 TS", 8);
        sub.Name = "_sub"; sub.AutoSize = false; sub.AutoEllipsis = true; sub.Height = 16;
        _urlCard.Controls.AddRange(new Control[] { urlCaption, _url, _btnCast, _btnClip, sub });
        _compat = new Control[]
        {
            Lab("MP4 / H.264 + AAC：直接播放", 8),
            Lab("MKV / AVI：自动换封装", 8),
            Lab("HEVC / 10bit：建议先转码", 8)
        };
        _urlCard.Controls.AddRange(_compat);
        var bFw = new FlatButton("防火墙", false, 76) { Height = 28, Quiet = true };
        bFw.Click += (_, _) => AllowFirewall();
        var bCache = new FlatButton("清缓存", false, 76) { Height = 28, Quiet = true };
        bCache.Click += (_, _) => ClearCache();
        _urlCard.Controls.AddRange(new Control[] { bFw, bCache });
        _urlCard.Tag = new Control[] { bFw, bCache };

        _strip = new Panel { BackColor = T.Card };
        _strip.Paint += (_, e) =>
        {
            using var pen = new Pen(T.Border);
            e.Graphics.DrawLine(pen, 0, 0, _strip.Width - 1, 0);
        };
        Controls.Add(_strip);
        _urlLab = new Label
        {
            Text = $"●  {_ip}:{_server.Port}", Font = new Font("Consolas", 8.5f), ForeColor = T.Ok,
            AutoSize = true, BackColor = T.Card, Location = new Point(18, 8), Cursor = Cursors.Hand
        };
        new ToolTip().SetToolTip(_urlLab, "本地媒体服务已启动；点击复制电视端安装地址");
        _urlLab.Click += (_, _) =>
        {
            try { Clipboard.SetText($"http://{_ip}:{_server.Port}/apk"); SetStatus("电视端安装地址已复制"); }
            catch { }
        };
        _status = new Label
        {
            Text = "就绪", Font = T.F(8.2f), ForeColor = T.Muted, AutoSize = false,
            AutoEllipsis = true, Height = 18, TextAlign = ContentAlignment.MiddleLeft, BackColor = T.Card
        };
        _ff = new Label
        {
            Text = string.IsNullOrEmpty(Media.Ffmpeg) ? "FFmpeg 未安装" : "FFmpeg 就绪",
            Font = T.F(8.2f), AutoSize = true, BackColor = T.Card, Cursor = Cursors.Hand,
            ForeColor = string.IsNullOrEmpty(Media.Ffmpeg) ? T.Warn : T.Ok
        };
        _ff.Click += (_, _) => InstallFfmpegTip();
        _mem = new Label
        {
            Text = "", Font = T.F(8.2f), ForeColor = T.Muted, AutoSize = false,
            Height = 18, Width = 172, TextAlign = ContentAlignment.MiddleRight, BackColor = T.Card
        };
        _strip.Controls.AddRange(new Control[] { _urlLab, _status, _ff, _mem });

        KeyDown += async (_, e) =>
        {
            if (ActiveControl is TextBox && e.KeyCode != Keys.Escape) return;
            if (e.KeyCode == Keys.Space) { e.SuppressKeyPress = true; await TogglePlayAsync(); }
            else if (e.KeyCode == Keys.Delete) RemoveSelected();
            else if (e.Control && e.KeyCode == Keys.O) { e.SuppressKeyPress = true; AddFiles(); }
            else if (e.KeyCode == Keys.F5 || (e.Control && e.KeyCode == Keys.R))
            {
                e.SuppressKeyPress = true;
                await DiscoverAsync();
            }
            else if (e.KeyCode == Keys.Escape && _mirroring) await StopMirrorAsync();
        };
        new ToolTip().SetToolTip(_btnMirror, "开始 / 停止电脑画面镜像\n镜像期间按 Esc 可停止");
        new ToolTip().SetToolTip(_btnMode, "低延迟：需 AirBridge TV，约 0.1–0.3 秒\n兼容：电视自带 DLNA，约 2–4 秒");
        Resize += (_, _) => LayoutAll();
        ResizeEnd += (_, _) => { LayoutAll(); SavePreferences(); };
        DragEnter += OnDragEnter;
        DragDrop += OnDragDrop;
        ResumeLayout();
        LayoutAll();
        UpdateListButtons();
    }

    // ---------------------------------------------------------------- 布局
    void LayoutAll()
    {
        int W = ClientSize.Width, H = ClientSize.Height;
        if (W < 320 || H < 240 || _header == null) return;

        const int headH = 76, stripH = 34, pad = 22, gap = 16;
        _header.SetBounds(0, 0, W, headH);
        _strip.SetBounds(0, H - stripH, W, stripH);
        _body.SetBounds(0, headH, W, Math.Max(160, H - headH - stripH));
        _btnHelp.SetBounds(W - 24 - _btnHelp.Width, 21, _btnHelp.Width, 34);
        _btnTv.SetBounds(_btnHelp.Left - 10 - _btnTv.Width, 21, _btnTv.Width, 34);

        _connection.SetBounds(pad, 20, W - pad * 2, 104);
        int rx = Math.Max(_connection.Width - 380, 600);
        var step2 = _connection.Controls["mirrorCaption"];
        var modeCaption = _connection.Controls["modeCaption"];
        if (step2 != null) step2.Location = new Point(rx, 14);
        if (modeCaption != null) modeCaption.Location = new Point(rx, 46);
        _btnMode.SetBounds(rx + 62, 40, 112, 36);
        _btnMirror.SetBounds(_connection.Width - 20 - 132, 38, 132, 40);
        _modeTip.SetBounds(rx, 82, _connection.Width - rx - 20, 18);
        int devW = Math.Max(230, Math.Min(330, rx - 248));
        _devFrame.SetBounds(20, 44, devW, 34);
        _devBox.SetBounds(8, 4, devW - 10, 26);
        _devHint.SetBounds(10, 6, Math.Max(60, devW - 38), 22);
        _btnRefresh.Location = new Point(_devFrame.Right + 10, 44);
        var ipButton = _connection.Controls.OfType<FlatButton>().FirstOrDefault(b => b.Text == "输入 IP");
        if (ipButton != null) ipButton.Location = new Point(_btnRefresh.Right + 8, 44);

        int workY = _connection.Bottom + gap;
        int workH = Math.Max(330, _body.Height - workY - 20);
        int rightW = Math.Clamp((int)(W * 0.35), 380, 430);
        int leftW = W - pad * 2 - gap - rightW;
        _left.SetBounds(pad, workY, leftW, workH);
        int rightX = _left.Right + gap;
        const int ctlH = 204;
        _ctlCard.SetBounds(rightX, workY, rightW, ctlH);
        _urlCard.SetBounds(rightX, _ctlCard.Bottom + gap, rightW, Math.Max(270, workH - ctlH - gap));

        _listTools[1].SetBounds(_left.Width - 20 - 68, 76, 68, 36);
        _listTools[0].SetBounds(_listTools[1].Left - 8 - 68, 76, 68, 36);
        int listY = 124;
        _lv.SetBounds(12, listY, _left.Width - 24, Math.Max(80, _left.Height - listY - 12));
        _hint.SetBounds(24, listY + Math.Max(30, _lv.Height / 2 - 62), _lv.Width - 24, 124);
        int specW = Math.Clamp(_lv.Width - 130 - 50 - 62 - 82 - 74 - 12, 96, 136);
        _lv.Columns[0].Width = Math.Max(130, _lv.Width - specW - 50 - 62 - 82 - 74 - 8);
        _lv.Columns[1].Width = specW;
        _lv.Columns[2].Width = 50;
        _lv.Columns[3].Width = 62;
        _lv.Columns[4].Width = 82;
        _lv.Columns[5].Width = 74;

        int cw = _ctlCard.Width;
        _now.SetBounds(18, 38, cw - 36, 24);
        _time.SetBounds(cw - 18 - 150, 66, 150, 16);
        _pos.SetBounds(18, 82, cw - 36, 22);
        _row.SetBounds(18, 108, cw - 36, 36);
        _vol.SetBounds(82, 148, Math.Max(80, cw - 144), 22);
        _volLabel.SetBounds(cw - 18 - 30, 149, 30, 20);
        _mirrorStats.SetBounds(18, 178, cw - 36, 18);

        int uw = _urlCard.Width, inner = uw - 36, uh = _urlCard.Height;
        int qualityGap = 7, qualityW = (inner - qualityGap * 3) / 4;
        for (int i = 0; i < _qualityOptions.Length; i++)
            _qualityOptions[i].SetBounds(18 + i * (qualityW + qualityGap), 44, qualityW, 48);
        _qualTip.SetBounds(18, 98, inner, 18);
        _chkAudio.Location = new Point(18, 124);
        _chkSeek.Location = new Point(Math.Min(174, uw / 2), 124);
        int shift = uh < 300 ? -12 : 0;
        var urlCaption = _urlCard.Controls["urlCaption"];
        if (urlCaption != null) urlCaption.Location = new Point(18, 160 + shift);
        _url.SetBounds(18, 188 + shift, Math.Max(90, inner - 64 - 60 - 16), 28);
        _btnCast.SetBounds(_url.Right + 8, 187 + shift, 64, 30);
        _btnClip.SetBounds(_btnCast.Right + 8, 187 + shift, 60, 30);
        var sub = _urlCard.Controls["_sub"];
        if (sub != null) sub.SetBounds(18, 225 + shift, inner, 16);

        bool showCompat = uh >= 380;
        for (int i = 0; i < _compat.Length; i++)
        {
            _compat[i].Visible = showCompat;
            _compat[i].Location = new Point(18, 254 + i * 22);
        }
        if (_urlCard.Tag is Control[] tools)
        {
            int ty = _urlCard.Height - 40;
            tools[0].SetBounds(18, ty, 76, 28);
            tools[1].SetBounds(102, ty, 76, 28);
        }

        int sx = W - 18;
        _ff.Location = new Point(sx - _ff.PreferredWidth, 8);
        _mem.SetBounds(_ff.Left - 172 - 18, 8, 172, 18);
        int stLeft = _urlLab.Right + 20;
        _status.SetBounds(stLeft, 8, Math.Max(80, _mem.Left - stLeft - 16), 18);
    }

    // ---------------------------------------------------------------- 设备
    async Task DiscoverAsync()
    {
        if (_discovering) return;
        _discovering = true;
        _btnRefresh.Enabled = false;
        _btnRefresh.Text = "搜索中…";
        _devState.Text = "搜索中";
        _devState.ForeColor = T.Muted;
        _devHint.Text = "正在搜索局域网里的电视…";
        _devHint.Visible = true;
        SetStatus("正在搜索局域网内的电视，请稍候…");
        try
        {
            List<DlnaDevice> devs;
            try
            {
                devs = await DlnaDevice.DiscoverAsync(TimeSpan.FromSeconds(2.6), s => SetStatus(s));
            }
            catch (Exception ex)
            {
                SetStatus("搜索失败：" + ex.Message);
                devs = new List<DlnaDevice>();
            }

            _devBox.Items.Clear();
            _lastDevices = devs;
            foreach (var d in devs) _devBox.Items.Add(d.Name);
            if (devs.Count == 0)
            {
                _devState.Text = "未找到";
                _devState.ForeColor = T.Warn;
                _devHint.Text = "未找到设备 · 点「输入 IP」手动添加";
                _devHint.Visible = true;
                SetStatus("未发现设备：确认电视在同一网络并已打开投屏，或点击「输入 IP」手动连接");
                return;
            }

            var last = LoadLast();
            int idx = 0;
            for (int i = 0; i < devs.Count; i++)
                if (devs[i].Udn == last || devs[i].Host == last) { idx = i; break; }
            _devBox.SelectedIndex = idx;
            SetStatus($"发现 {devs.Count} 台设备，已为你选择 {_lastDevices[idx].Name}");
        }
        finally
        {
            _discovering = false;
            _btnRefresh.Enabled = true;
            _btnRefresh.Text = "刷新设备";
        }
    }

    void OnPickDevice()
    {
        int i = _devBox.SelectedIndex;
        if (i < 0 || i >= _lastDevices.Count) return;
        _device = _lastDevices[i];
        _devState.Text = "已就绪";
        _devState.ForeColor = T.Ok;
        _devHint.Visible = false;
        SaveLast(string.IsNullOrEmpty(_device.Udn) ? _device.Host : _device.Udn);
        SetStatus($"已选择 {_device.Name} · {_device.Host}，现在可以开始镜像或投放媒体");
    }

    List<DlnaDevice> _lastDevices = new();

    void AskIp()
    {
        using var dlg = new Form
        {
            Text = "手动添加设备", FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(320, 150),
            MaximizeBox = false, MinimizeBox = false, BackColor = T.Card, Font = T.F(9),
        };
        var lbl = new Label
        {
            Text = "电视 IP 或 IP:端口", AutoSize = true, Location = new Point(16, 16),
            ForeColor = T.Text, BackColor = T.Card,
        };
        var txt = new TextBox
        {
            Location = new Point(16, 42), Width = 286, BorderStyle = BorderStyle.FixedSingle,
        };
        var tip = new Label
        {
            Text = "例 192.168.1.100 或 192.168.1.100:8199", AutoSize = true,
            Location = new Point(16, 70), ForeColor = T.Muted, BackColor = T.Card,
            Font = T.F(8.2f),
        };
        var ok = new FlatButton("连接", true, 76) { Location = new Point(226, 104) };
        dlg.Controls.AddRange(new Control[] { lbl, txt, tip, ok });
        ok.Click += async (_, _) =>
        {
            var ip = txt.Text.Trim();
            if (ip.Length == 0) return;
            dlg.Close();
            int? only = null;
            int ci = ip.IndexOf(':');
            if (ci > 0)
            {
                if (int.TryParse(ip[(ci + 1)..], out var pv)) only = pv;
                ip = ip[..ci];
            }
            SetStatus($"正在探测 {ip}…");
            var dev = await DlnaDevice.ProbeHostAsync(ip, only);
            if (dev == null && _lowLatency)
            {
                // RTP 镜像只需要电视 IP；没有 DLNA 描述也允许直接添加，启动后通过电视回执确认。
                dev = new DlnaDevice { Name = $"AirBridge TV · {ip}", Host = ip };
                SetStatus("已添加手动电视地址，开始镜像后将通过回执确认连接");
            }
            if (dev == null)
            {
                SetStatus("未发现兼容设备");
                MessageBox.Show(this,
                    $"在 {ip} 上没有读到 DLNA 设备描述。\n\n" +
                    "请确认：\n1. 电视已开启“多屏互动 / DLNA / 投屏”\n" +
                    "2. 电视与电脑位于同一网段\n" +
                    "3. 若使用 AirBridge TV，请先切到低延迟通道再输入 IP",
                    "AirBridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _lastDevices.Add(dev);
            _devBox.Items.Add(dev.Name);
            _devBox.SelectedIndex = _devBox.Items.Count - 1;
            SetStatus("已选择 " + dev.Name);
        };
        dlg.AcceptButton = null;
        txt.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) ok.PerformClick(); };
        dlg.ShowDialog(this);
    }

    // ---------------------------------------------------------------- 列表
    void AddFiles()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "选择要投屏的文件",
            Multiselect = true,
            Filter = "媒体文件|*.mp4;*.m4v;*.mkv;*.avi;*.mov;*.ts;*.mpg;*.flv;*.wmv;" +
                     "*.rmvb;*.mp3;*.m4a;*.flac;*.wav;*.aac;*.jpg;*.jpeg;*.png;*.gif;*.bmp;*.webp|" +
                     "全部文件|*.*",
        };
        if (dlg.ShowDialog(this) == DialogResult.OK) AddPaths(dlg.FileNames);
    }

    void AddFolder()
    {
        using var dlg = new FolderBrowserDialog { Description = "选择文件夹" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var paths = Directory.EnumerateFiles(dlg.SelectedPath)
            .Where(p => Media.VideoExt.Contains(Path.GetExtension(p))
                        || Media.AudioExt.Contains(Path.GetExtension(p))
                        || Media.ImageExt.Contains(Path.GetExtension(p)))
            .OrderBy(p => p);
        AddPaths(paths);
    }

    void AddPaths(IEnumerable<string> paths)
    {
        int n = 0;
        foreach (var p in paths)
        {
            var ext = Path.GetExtension(p);
            if (!Media.VideoExt.Contains(ext) && !Media.AudioExt.Contains(ext)
                && !Media.ImageExt.Contains(ext)) continue;
            if (!File.Exists(p)) continue;
            _list.Add(new Entry
            {
                Path = p,
                Title = Path.GetFileName(p),
                Kind = Media.KindOf(p),
                Size = new FileInfo(p).Length,
            });
            n++;
        }
        if (n > 0)
        {
            RefreshList();
            SetStatus($"已加入 {n} 个文件");
            _ = AnalyzeAllAsync();
        }
    }

    async Task AnalyzeAllAsync()
    {
        foreach (var e in _list.Where(x => !x.IsUrl && x.Plan == "待判断").ToList())
        {
            var entry = e;
            await Task.Run(() =>
            {
                var info = Media.Probe(entry.Path);
                entry.Duration = (int)info.Duration;
                entry.Spec = FormatSpec(entry.Kind, info);
                if (entry.Kind == "image")
                {
                    entry.Plan = "原图";
                    entry.Note = "图片原样显示到电视";
                    return;
                }
                var plan = Media.PlanLocal(entry.Path, info, "auto");
                entry.Note = plan.Note;
                entry.Plan = plan.Action switch
                {
                    "direct" => "直出",
                    "remux" => "换封装",
                    "transcode" => "转码",
                    _ => plan.Action,
                };
            });
            RefreshList();
        }
    }

    /// <summary>把 ffprobe 的结果压成列表里一列好读的规格：分辨率 · 视频编码 / 音频编码。</summary>
    static string FormatSpec(string kind, MediaInfo info)
    {
        string vc = (info.VCodec ?? "").ToLowerInvariant();
        string codec = vc switch
        {
            "h264" or "avc1" => "H.264",
            "hevc" or "h265" => "HEVC",
            "vp8" or "vp9" => vc.ToUpperInvariant(),
            "mpeg4" => "MPEG-4",
            "mpeg2video" => "MPEG-2",
            "wmv3" or "vc1" => "VC-1",
            "" => "",
            _ => vc.ToUpperInvariant(),
        };
        if (kind == "audio")
        {
            string ac = (info.ACodec ?? "").ToUpperInvariant();
            return ac.Length > 0 ? ac : "—";
        }
        string res = info.Width > 0 && info.Height > 0 ? $"{info.Width}×{info.Height}" : "";
        if (kind == "image") return res.Length > 0 ? res : "—";
        if (res.Length == 0 && codec.Length == 0) return "—";
        return res.Length > 0 && codec.Length > 0 ? $"{res} · {codec}" : res + codec;
    }

    void RefreshList()
    {
        _lv.BeginUpdate();
        _lv.Items.Clear();
        for (int i = 0; i < _list.Count; i++)
        {
            var e = _list[i];
            var kind = e.Kind switch { "audio" => "音频", "image" => "图片", _ => "视频" };
            string duration = e.Duration > 0 ? Fmt(e.Duration) : "—";
            string size = e.IsUrl ? "链接" : Fmt(e.Size);
            string name = (i == _index ? "▶  " : "") + e.Title;
            var it = new ListViewItem(new[]
            {
                name, e.Spec.Length > 0 ? e.Spec : "—", kind, duration, size, e.Plan
            })
            {
                ToolTipText = $"{(e.IsUrl ? e.Url : e.Path)}\n{e.Plan}" +
                              (e.Note.Length > 0 ? " · " + e.Note : "")
            };
            if (i == _index)
            {
                it.BackColor = T.PrimarySoft;
                it.ForeColor = T.PrimaryDown;
            }
            _lv.Items.Add(it);
        }
        _lv.EndUpdate();
        int total = 0;
        foreach (var x in _list) total += Math.Max(0, x.Duration);
        _count.Text = _list.Count == 0 ? "0 项" : total > 0 ? $"{_list.Count} 项 · {Fmt(total)}" : $"{_list.Count} 项";
        _count.Width = Math.Max(52, TextRenderer.MeasureText(_count.Text, _count.Font).Width + 18);
        if (_hint != null) _hint.Visible = _list.Count == 0;
        if (_index >= 0 && _index < _lv.Items.Count)
        {
            _lv.Items[_index].Selected = true;
            _lv.EnsureVisible(_index);
        }
        UpdateListButtons();
    }

    void UpdateListButtons()
    {
        if (_listTools == null || _listTools.Length < 2) return;
        _listTools[0].Enabled = _lv.SelectedIndices.Count > 0;
        _listTools[1].Enabled = _list.Count > 0;
    }

    void OpenSelectedFolder()
    {
        if (_lv.SelectedIndices.Count == 0) return;
        int i = _lv.SelectedIndices[0];
        if (i < 0 || i >= _list.Count || _list[i].IsUrl || !File.Exists(_list[i].Path)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_list[i].Path}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex) { SetStatus("无法打开所在文件夹：" + ex.Message); }
    }

    void RemoveSelected()
    {
        if (_lv.SelectedIndices.Count == 0) return;
        int i = _lv.SelectedIndices[0];
        if (i < 0 || i >= _list.Count) return;
        bool removingCurrent = i == _index;
        if (removingCurrent) _ = StopAsync();
        _list.RemoveAt(i);
        if (removingCurrent)
        {
            _index = -1;
            _now.Text = "还没有正在播放的内容";
        }
        else if (i < _index) _index--;
        RefreshList();
        SetStatus("已从播放列表移除，原文件未受影响");
    }

    void ClearList()
    {
        _ = StopAsync();
        _list.Clear();
        _index = -1;
        RefreshList();
        _now.Text = "还没有正在播放的内容";
        SetStatus("播放列表已清空，原文件未受影响");
    }

    // ---------------------------------------------------------------- 投屏
    async Task CastAsync(int i)
    {
        if (i < 0 || i >= _list.Count) return;
        if (_device == null)
        {
            MessageBox.Show(this, "请先选择一个接收设备。\n如果列表为空，点“刷新”或“输入 IP”。",
                "AirBridge");
            return;
        }

        var e = _list[i];
        _index = i;
        _seekMode = _chkSeek.Checked;
        RefreshList();
        _now.Text = e.Title;
        SetStatus("正在投放…");

        try
        {
            var (url, mime) = await PrepareAsync(e);
            long? size = !e.IsUrl && e.Kind == "image" ? e.Size : null;
            await _device.SetUriAsync(url, e.Title, mime, e.Kind, size);
            _playing = true;
            _castAt = DateTime.Now;
            _pausedAt = default;
            _missPolls = 0;
            SetStatus("已投放");
            _devState.Text = "播放中";
            _devState.ForeColor = T.Ok;
            _posTimer.Start();
            if (e.Kind == "image") StartSlideshow();
        }
        catch (Exception ex)
        {
            SetStatus("投放失败：" + ex.Message);
        }
    }

    async Task<(string Url, string Mime)> PrepareAsync(Entry e)
    {
        if (e.IsUrl)
        {
            var low = e.Url.Split('?')[0].ToLowerInvariant();
            if (low.EndsWith(".m3u8") || low.EndsWith(".m3u"))
            {
                var plan = Media.PlanHls(e.Url);
                if (plan.Action == "relay")
                {
                    var item = _server.AddPipe(plan.Args, plan.Mime, e.Kind, "live.ts");
                    return (BuildUrl(item, "live.ts"), plan.Mime);
                }
                return (e.Url, plan.Mime);
            }
            var rp = Media.PlanRemote(e.Url);
            return (e.Url, rp.Mime);
        }

        // 图片不走转码决策：电视看图和看视频是两条路
        if (e.Kind == "image")
        {
            var img = _server.AddFile(e.Path);
            return (BuildUrl(img, e.Title), img.Mime);
        }

        var info = await Task.Run(() => Media.Probe(e.Path));
        var p = Media.PlanLocal(e.Path, info, Quality());
        e.Note = p.Note;
        e.Plan = p.Action switch
        {
            "direct" => "直出",
            "remux" => "换封装",
            "transcode" => "转码",
            _ => p.Action,
        };
        RefreshList();

        if (p.Action == "direct")
        {
            var it = _server.AddFile(e.Path);
            return (BuildUrl(it, e.Title), p.Mime);
        }

        // 换封装本身很快，先落成 faststart 的 MP4：老电视兼容最好，还能拖进度
        if (p.Action == "remux" || _seekMode)
        {
            SetStatus(p.Action == "remux" ? "正在换封装（不重编码）…" : "正在转码成可拖动文件，请稍候…");
            var outPath = await Task.Run(() => RenderToCache(e.Path, p));
            var it2 = _server.AddFile(outPath);
            return (BuildUrl(it2, Path.GetFileName(outPath)), "video/mp4");
        }

        SetStatus(p.Note);
        var suffix = p.Mime == "video/mp2t" ? ".ts" : ".mp4";
        var pipe = _server.AddPipe(p.Args, p.Mime, e.Kind, e.Title + suffix);
        return (BuildUrl(pipe, e.Title + suffix), p.Mime);
    }

    string Quality() => _rad30.Checked ? "hp" : _radLow.Checked ? "ll" : _radHigh.Checked ? "high" : "flow";

    string BuildUrl(MediaItem item, string name) =>
        $"http://{_ip}:{_server.Port}/m/{item.Token}/{Uri.EscapeDataString(name)}";

    /// <summary>把 ffmpeg 的 pipe 参数改成写文件：去掉 -f，movflags 换成 faststart。</summary>
    static List<string> ToFileArgs(List<string> args, string outPath, string ext)
    {
        var l = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] == "pipe:1") { l.Add(outPath); continue; }
            if (args[i] == "-f") { i++; continue; }
            if (args[i] == "-movflags") { i++; continue; }
            l.Add(args[i]);
        }
        if (ext == ".mp4" && !l.Contains("-movflags"))
        {
            // 放在输出文件之前
            l.Insert(l.Count - 1, "-movflags");
            l.Insert(l.Count - 1, "+faststart");
        }
        return l;
    }

    string RenderToCache(string src, Plan plan)
    {
        var dir = Path.Combine(Path.GetTempPath(), "AirBridgeCache");
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.EnumerateFiles(dir, "*.mp4"))
        {
            try { if (File.GetLastWriteTime(old) < DateTime.Now.AddHours(-3)) File.Delete(old); }
            catch { }
        }
        var outPath = Path.Combine(dir, $"{DateTime.Now:HHmmss}.mp4");
        var args = ToFileArgs(plan.Args, outPath, ".mp4");

        var psi = new ProcessStartInfo(args[0])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        for (int i = 1; i < args.Count; i++) psi.ArgumentList.Add(args[i]);
        using var proc = Process.Start(psi);
        proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return outPath;
    }

    async Task CastUrlAsync()
    {
        var url = _url.Text.Trim();
        if (url.Length == 0) return;
        if (!url.StartsWith("http://") && !url.StartsWith("https://"))
            url = "http://" + url;
        var e = new Entry
        {
            IsUrl = true,
            Url = url,
            Title = url.Split('/').Last().Split('?')[0],
            Kind = "video",
            Plan = "链接",
            Spec = "网络",
        };
        if (string.IsNullOrEmpty(e.Title)) e.Title = url;
        _list.Add(e);
        RefreshList();
        await CastAsync(_list.Count - 1);
    }

    void FromClipboard()
    {
        try
        {
            var t = Clipboard.GetText().Trim();
            if (t.Length == 0) { SetStatus("剪贴板为空"); return; }
            _url.Text = t;
            SetStatus("已填入链接，点“投屏”");
        }
        catch { SetStatus("读取剪贴板失败"); }
    }

    // ---------------------------------------------------------------- 屏幕镜像
    void ToggleMode()
    {
        if (_mirroring) { SetStatus("请先停止镜像，再切换投屏通道"); return; }
        _lowLatency = !_lowLatency;
        _btnMode.Text = _lowLatency ? "低延迟通道" : "兼容通道";
        _modeTip.Text = _lowLatency ? "AirBridge TV · 推荐" : "电视自带 DLNA · 2–4 秒";
        _modeTip.ForeColor = _lowLatency ? T.Ok : T.Muted;
        _chkAudio.Enabled = _lowLatency;
        SetStatus(_lowLatency
            ? "已切换低延迟通道：电视上打开 AirBridge TV，延迟约 0.1–0.3 秒"
            : "已切换兼容通道：使用电视自带 DLNA 播放器，延迟约 2–4 秒");
        SavePreferences();
    }

    void UpdateMirrorControls()
    {
        if (_btnMirror == null) return;
        _btnMirror.Text = _mirrorBusy ? (_mirroring ? "正在停止…" : "正在启动…") : (_mirroring ? "停止镜像" : "开始镜像");
        _btnMirror.Enabled = !_mirrorBusy;
        _btnMode.Enabled = !_mirroring && !_mirrorBusy;
        foreach (var option in _qualityOptions) option.Enabled = !_mirroring && !_mirrorBusy;
        _chkAudio.Enabled = _lowLatency && !_mirroring && !_mirrorBusy;
    }

    async Task ToggleMirrorAsync()
    {
        if (_mirrorBusy) return;
        if (_mirroring)
        {
            _mirrorBusy = true;
            UpdateMirrorControls();
            try { await StopMirrorAsync(); }
            finally { _mirrorBusy = false; UpdateMirrorControls(); }
            return;
        }
        if (_device == null)
        {
            SetStatus("请先选择一台电视；找不到设备时点击「输入 IP」");
            _devBox.Focus();
            return;
        }
        if (!_lowLatency && string.IsNullOrEmpty(Media.Ffmpeg))
        {
            SetStatus("兼容通道需要 FFmpeg；可查看底部安装说明，或改用低延迟通道");
            return;
        }

        _mirrorBusy = true;
        UpdateMirrorControls();
        try
        {
            if (_lowLatency) await StartRtpMirrorAsync();
            else await StartDlnaMirrorAsync();
        }
        finally
        {
            _mirrorBusy = false;
            UpdateMirrorControls();
        }
    }

    /// <summary>低延迟通道：RTP/H.264 直推，电视端硬解。</summary>
    async Task StartRtpMirrorAsync()
    {
        // 先把可能还在跑的 DLNA 直播停掉，否则电视上会有两路流抢画面
        try { if (_liveItem?.Pipe != null) _liveItem.Pipe.Kill(true); } catch { }
        _liveItem = null;
        if (_device != null) { try { await _device.StopAsync(); } catch { } }

        // 有原生模块就不必探测 ffmpeg（那要白跑两轮 2.5 秒的试编码）
        bool native = MirrorEngine.NativeExe != null;
        if (!native) ScreenCast.Probe();
        SetStatus(native ? "正在启动原生采集…" : "正在启动 ffmpeg 采集…");

        var m = new MirrorEngine();
        m.Audio = _chkAudio?.Checked ?? true;
        bool ok = await m.StartAsync(_device.Host, Quality(), ScreenCast.HwOk, ScreenCast.DdaOk);
        if (!ok)
        {
            string err = m.Error;
            m.Dispose();
            SetStatus("低延迟启动失败：" + err);
            Log.W("rtp mirror fail: " + err);
            return;
        }

        _rtp = m;
        _mirroring = true;
        _playing = true;
        UpdateMirrorControls();
        _castAt = DateTime.Now;
        _pausedAt = default;
        _btnMirror.Text = "停止镜像";
        _now.Text = $"电脑画面 {m.Width}×{m.Height} @ {m.Fps}fps";
        _time.Text = $"{m.FpsNow}fps";
        _pos.Maximum = 100; _pos.Value = 0; _pos.Invalidate();
        _devState.Text = "镜像中";
        _devState.ForeColor = T.Ok;
        SetStatus($"镜像已启动（{m.Width}×{m.Height}@{m.Fps} · " +
                  $"{(m.Backend == "native" ? "原生采集" : "ffmpeg")}{(m.Audio ? " · 带声音" : "")}），等待电视回执…");

        CheckAckLater(m);
    }

    async void CheckAckLater(MirrorEngine m)
    {
        for (int i = 0; i < 6; i++)
        {
            await Task.Delay(1200);
            if (!_mirroring || _rtp != m) return;
            if (m.Confirmed)
            {
                BeginInvoke(() =>
                {
                    if (_rtp != m) return;
                    SetStatus($"电视已接收（{m.ConfirmedFrom}）{m.Width}×{m.Height}@{m.Fps}fps");
                    _devState.Text = "镜像中";
                    _devState.ForeColor = T.Ok;
                });
                return;
            }
        }
        if (_mirroring && _rtp == m)
        {
            BeginInvoke(() =>
            {
                if (_rtp != m) return;
                SetStatus("电视没有回执：请确认电视上已打开 AirBridge TV 应用（没装的话切到「兼容」通道）");
                _devState.Text = "无回执";
                _devState.ForeColor = T.Warn;
            });
        }
    }

    /// <summary>兼容通道：DLNA/MPEG-TS 直播，电视自带播放器解码。</summary>
    async Task StartDlnaMirrorAsync()
    {
        Log.W($"mirror start dev={_device?.Name ?? "null"} ffmpeg={Media.Ffmpeg}");
        var (w, h, fps, kbps) = ScreenCast.Profile(Quality());
        SetStatus("正在启动抓屏…");

        MediaItem item = null;
        string usedNote = "";
        // 抓屏方式 × 编码器逐级降级：ddagrab+h264_mf → ddagrab+libx264 → gdigrab+h264_mf → gdigrab+libx264
        foreach (var (dda, hw) in new[] { (true, true), (true, false), (false, true), (false, false) })
        {
            try
            {
                var it = _server.AddPipe(ScreenCast.Args(w, h, fps, kbps, hw, dda),
                                         "video/mp2t", "video", "screen.ts");
                var prime = await ScreenCast.FirstChunkAsync(it.Pipe, 2600);
                if (prime != null && prime.Length > 0)
                {
                    it.Prime = prime;
                    item = it;
                    usedNote = (dda ? "桌面复制" : "GDI 抓屏") + " + " + (hw ? "硬件编码" : "软件编码");
                    Log.W($"mirror combo ok dda={dda} hw={hw} pid={it.Pipe.Id} prime={prime.Length}");
                    break;
                }
                Log.W($"mirror combo dead dda={dda} hw={hw} exited={it.Pipe.HasExited}");
                try { it.Pipe.Kill(true); } catch { }
            }
            catch (Exception ex) { Log.W($"mirror combo err {ex.Message}"); }
        }
        if (item == null)
        {
            SetStatus("抓屏启动失败，详见 %TEMP%\\AirBridge.log");
            return;
        }

        _liveItem = item;
        _mirroring = true;
        _playing = true;
        UpdateMirrorControls();
        _castAt = DateTime.Now;
        _pausedAt = default;
        _missPolls = 0;
        _btnMirror.Text = "停止镜像";
        _now.Text = $"电脑画面 {w}×{h} @ {fps}fps";
        _time.Text = "直播中";
        _pos.Maximum = 100; _pos.Value = 0; _pos.Invalidate();

        try
        {
            var url = BuildUrl(item, "screen.ts");
            Log.W("mirror seturi " + url);
            await _device.SetUriAsync(url, "电脑画面", "video/mp2t", "video", null);
            SetStatus($"正在投屏画面 {w}×{h}@{fps}（{usedNote}，延迟约 1–2 秒）");
            _devState.Text = "投屏中";
            _devState.ForeColor = T.Ok;
            Log.W("mirror seturi ok");
        }
        catch (Exception ex)
        {
            Log.W("mirror seturi fail " + ex.Message);
            SetStatus("投屏失败：" + ex.Message);
            await StopMirrorAsync();
        }
    }

    async Task StopMirrorAsync()
    {
        _mirroring = false;
        _playing = false;
        _btnMirror.Text = "开始镜像";
        try { if (_liveItem?.Pipe != null) _liveItem.Pipe.Kill(true); } catch { }
        _liveItem = null;
        try { _rtp?.Dispose(); } catch { }
        _rtp = null;
        _time.Text = "0:00 / 0:00";
        _pos.Value = 0; _pos.Invalidate();
        if (_device != null) { try { await _device.StopAsync(); } catch { } }
        _devState.Text = "已就绪";
        _devState.ForeColor = T.Ok;
        _mirrorStats.Text = "镜像未启动 · 静态画面不占用持续采集资源";
        if (_index < 0) _now.Text = "还没有正在播放的内容";
        SetStatus("镜像已停止");
        UpdateMirrorControls();
    }

    async Task TogglePlayAsync()
    {
        if (_device == null || _index < 0)
        {
            if (_list.Count > 0) await CastAsync(Math.Max(0, _index));
            return;
        }
        try
        {
            if (_playing)
            {
                await _device.PauseAsync();
                _playing = false;
                _pausedAt = DateTime.Now;
                SetStatus("已暂停");
            }
            else
            {
                await _device.PlayAsync();
                _playing = true;
                if (_pausedAt != default) { _castAt += DateTime.Now - _pausedAt; _pausedAt = default; }
                SetStatus("播放中");
            }
        }
        catch (Exception ex) { SetStatus("控制失败：" + ex.Message); }
    }

    async Task StopAsync()
    {
        _posTimer.Stop();
        _playing = false;
        SetStatus("已停止");
        if (_device != null)
        {
            try { await _device.StopAsync(); } catch { }
        }
    }

    /// <summary>老电视（BDLE、部分国产 4.4 中间件）既不报位置也不报时长，用本地计时兜底。</summary>
    int LocalPos()
    {
        var el = (DateTime.Now - _castAt).TotalSeconds;
        if (_pausedAt != default) el -= (DateTime.Now - _pausedAt).TotalSeconds;
        return (int)Math.Max(0, el);
    }

    async Task PollPositionAsync()
    {
        if (_device == null || _index < 0) return;
        try
        {
            var (cur, dur) = await _device.PositionAsync();
            int known = _index >= 0 && _index < _list.Count ? _list[_index].Duration : 0;
            if (dur <= 0) dur = known;
            if (cur == 0 && dur > 0 && _playing) cur = LocalPos();

            if (cur == 0 && dur == 0)
            {
                // 真的什么都没有（图片、直播流），别一直空轮询
                if (++_missPolls >= 4) { _posTimer.Stop(); if (_playing) { _playing = false; SetStatus("播放结束"); } }
                return;
            }
            _missPolls = 0;

            if (known > 0 && _playing && LocalPos() > known + 2)
            {
                _playing = false;
                _posTimer.Stop();
                SetStatus("播放结束");
            }

            _time.Text = $"{Fmt(cur)} / {Fmt(dur)}";
            if (dur > 0)
            {
                _pos.Maximum = dur;
                if (!_scrub)
                {
                    int v = Math.Min(cur, dur);
                    if (v != _pos.Value) { _pos.Value = v; _pos.Invalidate(); }
                }
            }
        }
        catch { }
    }

    static string Fmt(int s)
    {
        s = Math.Max(0, s);
        int h = s / 3600, m = s % 3600 / 60, sec = s % 60;
        return h > 0 ? $"{h}:{m:00}:{sec:00}" : $"{m}:{sec:00}";
    }

    void StartSlideshow()
    {
        _slideCts?.Cancel();
        _slideCts = new CancellationTokenSource();
        var token = _slideCts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(6000, token).ContinueWith(_ => { });
                if (token.IsCancellationRequested) return;
                int next = _index + 1;
                if (next < _list.Count && _list[next].Kind == "image")
                    BeginInvoke(new Action(async () => await CastAsync(next)));
                else return;
            }
        });
    }

    // ---------------------------------------------------------------- 状态
    void SetStatus(string text)
    {
        if (InvokeRequired) { BeginInvoke(new Action(() => SetStatus(text))); return; }
        _status.Text = text;
    }



    void UpdateStats()
    {
        try
        {
            long mb = Environment.WorkingSet / 1048576;   // 不碰 Process API，省一次内核往返
            var text = $"内存 {mb} MB · 已传 {Fmt(_server.Bytes)}";
            if (_mem.Text != text) _mem.Text = text;   // 文本没变就不重绘

            if (_mirroring && _rtp != null)
            {
                string t = _rtp.FpsNow > 0
                    ? $"{_rtp.FpsNow}fps · {_rtp.KbpsNow / 1000.0:0.0} Mbps"
                    : "静止";
                if (_time.Text != t) _time.Text = t;

                // 常用指标放在播放卡，诊断细节留在状态栏，避免首屏被技术参数淹没。
                var detail = new System.Text.StringBuilder();
                detail.Append(_rtp.Backend == "native" ? "原生采集" : "FFmpeg 采集");
                if (_rtp.EncodeMs > 0) detail.Append($" · 编码 {_rtp.EncodeMs:0.0} ms");
                if (_rtp.EncoderPending > 0) detail.Append($" · 队列 {_rtp.EncoderPending} 帧");
                detail.Append($" · 已发 {Fmt(_rtp.PayloadBytes)}");
                if (_rtp.AudioPackets > 0)
                    detail.Append($" · 声音 {_rtp.AudioRate / 1000.0:0.#} kHz");
                else if (_chkAudio?.Checked == true) detail.Append(" · 等待声音采集");
                // 电视端每秒回传的链路统计（APK 1.8+）：重传/丢包/音频修复/自适应码率
                if (_rtp.HasTvStats)
                {
                    if (_rtp.Retransmits > 0 || _rtp.TvUnrecovered > 0 || _rtp.TvRecovered > 0)
                        detail.Append($" · 重传 {_rtp.Retransmits} 丢包 {_rtp.TvUnrecovered} 恢复 {_rtp.TvRecovered}");
                    if (_rtp.TvAudioRecovered > 0) detail.Append($" · 音频修复 {_rtp.TvAudioRecovered}");
                    if (_rtp.TvAudioPads > 0 || _rtp.TvAudioResync > 0)
                        detail.Append($" · 音频补音 {_rtp.TvAudioPads}/重同步 {_rtp.TvAudioResync}");
                    if (_rtp.TvAudioHoles > 0) detail.Append($" · 音频丢块 {_rtp.TvAudioHoles}");
                    if (_rtp.TvVideoSync > 0) detail.Append($" · 画面重新同步 {_rtp.TvVideoSync}");
                    if (_rtp.TargetKbps != _rtp.BitrateKbps)
                        detail.Append($" · 码率自适应 {_rtp.TargetKbps / 1000.0:0.0} Mbps");
                }
                _mirrorStats.Text = detail.ToString();

                string state = _rtp.Confirmed ? "镜像运行中" : (_rtp.Restarts > 0 ? "正在自动重连" : "已启动，等待电视回执");
                SetStatus($"{state} · {_rtp.Width}×{_rtp.Height}@{_rtp.FpsNow}fps · " +
                          $"{_rtp.KbpsNow / 1000.0:0.0} Mbps" + (_rtp.FpsNow == 0 ? " · 画面无变化，暂停采集" : ""));

                string st = _rtp.Confirmed ? "镜像中" : (_rtp.Restarts > 0 ? "重连中" : "等待电视");
                if (_devState.Text != st)
                {
                    _devState.Text = st;
                    _devState.ForeColor = _rtp.Confirmed ? T.Ok : T.Muted;
                }
                if (_rtp.Restarts > _lastRestarts)
                {
                    // 抓屏掉线重连过，告诉用户一声，不要以为是程序卡了
                    _lastRestarts = _rtp.Restarts;
                    SetStatus($"采集中断过 {_rtp.Restarts} 次，已自动恢复");
                }
            }
        }
        catch { }
    }

    int _lastRestarts;

    static string Fmt(long n)
    {
        string[] u = { "B", "KB", "MB", "GB" };
        double v = n;
        int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{n} B" : $"{v:0.0} {u[i]}";
    }

    // ---------------------------------------------------------------- 拖放
    void OnDragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
    }

    void OnDragDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            AddPaths(files);
    }

    // ---------------------------------------------------------------- 工具
    void AllowFirewall()
    {
        var port = _server.Port;
        var cmd = $"/c netsh advfirewall firewall add rule name=\"AirBridge {port}\" " +
                  $"dir=in action=allow protocol=TCP localport={port} && " +
                  $"netsh advfirewall firewall add rule name=\"AirBridge UDP {port}\" " +
                  $"dir=in action=allow protocol=UDP localport={port}";
        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", cmd)
            { Verb = "runas", UseShellExecute = true, CreateNoWindow = true });
            SetStatus("已请求管理员权限添加防火墙规则");
        }
        catch { SetStatus("已取消"); }
    }

    [DllImport("user32.dll")]
    static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    void OpenMiracast()
    {
        const byte VK_LWIN = 0x5B, VK_K = 0x4B, KEYUP = 0x02;
        keybd_event(VK_LWIN, 0, 0, UIntPtr.Zero);
        keybd_event(VK_K, 0, 0, UIntPtr.Zero);
        keybd_event(VK_K, 0, KEYUP, UIntPtr.Zero);
        keybd_event(VK_LWIN, 0, KEYUP, UIntPtr.Zero);
        SetStatus("已打开系统“投影”面板（需电视支持 Miracast）");
    }

    void ClearCache()
    {
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "AirBridgeCache");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            SetStatus("转码缓存已清空");
        }
        catch { SetStatus("清空失败，文件可能正在使用"); }
    }

    void InstallFfmpegTip()
    {
        MessageBox.Show(this,
            "FFmpeg 负责两件事：\n" +
            "1. 把 MKV/AVI 换成电视认识的 MP4（不重编码，几乎不耗 CPU）\n" +
            "2. 把 m3u8 直播流中继成电视能播的 MPEG-TS\n\n" +
            "安装方法（任选其一）：\n" +
            "· 在 PowerShell 执行：winget install Gyan.FFmpeg\n" +
            "· 或下载后把 ffmpeg.exe / ffprobe.exe 放进程序目录的 bin 文件夹\n\n" +
            "装好后重启本程序即可识别。",
            "安装 FFmpeg");
    }

    void ShowTvApk()
    {
        string url = $"http://{_ip}:{_server.Port}/apk";
        string apk = Media.ApkPath ?? @"dist\tv\AirBridgeTV.apk";
        string size = "";
        try { size = " · " + new FileInfo(apk).Length / 1024 + " KB"; } catch { }
        try { Clipboard.SetText(url); } catch { }

        MessageBox.Show(this,
            "电视端接收端 AirBridge TV（安卓 4.1–4.4 可用" + size + "）\n\n" +
            "① 电视与本机在同一网段（同一路由器即可，无线有线都行）\n" +
            "② 在电视上打开任意浏览器，访问下面这个地址（已复制到剪贴板）\n" +
            "      " + url + "\n" +
            "③ 下载完直接点安装；首次安装需在电视上允许「未知来源」\n" +
            "      （设置 → 安全 → 未知来源，或装机时弹出的提示里选允许）\n" +
            "④ 打开 AirBridge TV，屏幕显示电视 IP 与「等待投屏」即可\n" +
            "⑤ 回到这里点「刷新」，列表里会出现一台 AirBridge TV，选中就能投\n\n" +
            "浏览器下载不了的话：\n" +
            "· 用当贝市场的「远程推送」把安装包从电脑推过去\n" +
            "· 或者把安装包拷到 U 盘，插电视用文件管理器装\n\n" +
            "安装包位置：" + apk,
            "电视端安装包");
    }

    void ShowHelp()
    {
        string native = MirrorEngine.NativeExe == null
            ? "原生采集模块缺失（dist\\bin\\AirBridge.Native.exe），将退回 ffmpeg"
            : "原生采集模块就绪 · " + MirrorEngine.NativeInfo();

        MessageBox.Show(this,
            "画面镜像（低延迟通道）\n" +
            "1. 电视与电脑连同一个 Wi-Fi / 路由器\n" +
            "2. 电视上装好并打开 AirBridge TV（点右上角「电视端安装」看安装方法）\n" +
            "3. 在「01 连接电视」里点「刷新设备」等它自己出现，或点「输入 IP」填电视 IP\n" +
            "4. 在「02 开始镜像」里选好画质，点「开始镜像」；再点一次停止\n\n" +
            "画质四档（不是滤镜，是真实的采集/编码参数）：\n" +
            "· 流畅 960×540@60，2.5 Mbps —— 默认。满屏动画下能跑到 56–60 fps，\n" +
            "   吃掉约 1.8 个核心，是这台机器唯一能稳定 60 的档位\n" +
            "· 清晰 1280×720@45，4.5 Mbps —— 文字更清楚，编码约 2.2 个核心；\n" +
            "   能跑 24–45 fps，具体取决于当时还开着什么程序\n" +
            "· 低延迟 1280×720@30，3 Mbps —— 编码队列几乎不积压，画面跟手优先\n" +
            "· 实验 1920×1080@30，5 Mbps —— 本机只有 9–18 fps，仅作对照\n\n" +
            "声音\n" +
            "· 勾上「同步系统声音」，电脑上正在播的声音会一起过去（不是麦克风）\n" +
            "· 走独立端口，和画面互不牵连；48 kHz 立体声约 1.5 Mbps\n" +
            "· 音画同轴：音频时间戳会补上视频管道排队的时间，换画质档位也不用重调\n" +
            "· 电视上没声音，先确认装的是 1.6 版 APK（旧版只收画面）\n\n" +
            "文件投屏（兼容通道）\n" +
            "· 左侧添加文件，双击即投；MKV/AVI 会自动换封装\n" +
            "· 兼容通道走电视自带播放器，延迟 2–4 秒，只适合放片\n\n" +
            native + "\n" +
            "状态栏会写明当前后端、编码耗时和编码队列；" +
            "画面完全不动时没有新帧是正常的（事件驱动采集，静态不耗 CPU）。",
            "使用说明");
    }

    // ---------------------------------------------------------------- 偏好与设备记忆
    static string ConfigFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AirBridge", "preferences.ini");

    void LoadPreferences()
    {
        int savedLeft = int.MinValue, savedTop = int.MinValue;
        try
        {
            if (!File.Exists(ConfigFile)) return;
            foreach (var line in File.ReadLines(ConfigFile))
            {
                int split = line.IndexOf('=');
                if (split <= 0) continue;
                string key = line[..split].Trim(), value = line[(split + 1)..].Trim();
                switch (key)
                {
                    case "quality" when value is "flow" or "hp" or "ll" or "high":
                        _savedQuality = value; break;
                    case "volume" when int.TryParse(value, out var volume):
                        _volume = Math.Clamp(volume, 0, 100); break;
                    case "audio" when bool.TryParse(value, out var audio):
                        _savedAudio = audio; break;
                    case "seek" when bool.TryParse(value, out var seek):
                        _savedSeek = seek; break;
                    case "lowLatency" when bool.TryParse(value, out var low):
                        _lowLatency = low; break;
                    case "width" when int.TryParse(value, out var width) && width >= 1060:
                        ClientSize = new Size(width, ClientSize.Height); break;
                    case "height" when int.TryParse(value, out var height) && height >= 760:
                        ClientSize = new Size(ClientSize.Width, height); break;
                    case "left" when int.TryParse(value, out var left):
                        savedLeft = left; break;
                    case "top" when int.TryParse(value, out var top):
                        savedTop = top; break;
                }
            }
            // 窗口位置只在还落在某块屏幕内时恢复，避免换了显示器后窗口跑到看不见的地方。
            if (savedLeft != int.MinValue && savedTop != int.MinValue)
            {
                var bounds = new Rectangle(savedLeft, savedTop, Math.Max(1060, ClientSize.Width), 80);
                if (Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(bounds)))
                {
                    StartPosition = FormStartPosition.Manual;
                    Location = new Point(savedLeft, savedTop);
                }
            }
        }
        catch { /* 配置损坏时使用安全默认值，不影响启动。 */ }
    }

    void SavePreferences()
    {
        if (_status == null) return;   // 控件尚未建完时由构造流程自己兜底，别写半截配置
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigFile));
            string quality = _rad30?.Checked == true ? "hp" : _radLow?.Checked == true ? "ll" :
                _radHigh?.Checked == true ? "high" : "flow";
            var lines = new[]
            {
                $"quality={quality}", $"volume={_vol?.Value ?? _volume}",
                $"audio={_chkAudio?.Checked ?? _savedAudio}", $"seek={_chkSeek?.Checked ?? _savedSeek}",
                $"lowLatency={_lowLatency}", $"width={ClientSize.Width}", $"height={ClientSize.Height}",
                $"left={Left}", $"top={Top}"
            };
            File.WriteAllLines(ConfigFile, lines);
        }
        catch { }
    }

    // ---------------------------------------------------------------- 设备记忆
    static string LastFile => Path.Combine(AppContext.BaseDirectory, "last_device.txt");

    static string LoadLast()
    {
        try { return File.Exists(LastFile) ? File.ReadAllText(LastFile).Trim() : ""; }
        catch { return ""; }
    }

    static void SaveLast(string key)
    {
        try { File.WriteAllText(LastFile, key); } catch { }
    }
}


