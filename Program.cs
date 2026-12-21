using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using System.Xml.Linq;

namespace WebDavPlayer
{
    static class Program
    {
        public static string TrustHost;

        [STAThread]
        static void Main()
        {
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; }
            catch { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.DefaultConnectionLimit = 64;
            // самоподписанный сертификат разрешён только для вашего сервера
            ServicePointManager.ServerCertificateValidationCallback = (s, cert, chain, err) =>
            {
                if (err == SslPolicyErrors.None) return true;
                var r = s as HttpWebRequest;
                return r != null && TrustHost != null &&
                       r.RequestUri.Host.Equals(TrustHost, StringComparison.OrdinalIgnoreCase);
            };
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    static class Dpi
    {
        public static readonly float K = Get();
        static float Get()
        {
            try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f; }
            catch { return 1f; }
        }
        public static int S(int x) { return (int)Math.Round(x * K); }
    }

    // ---------- настройки (шифруются DPAPI, только для вашей учётки Windows) ----------
    class Cfg
    {
        public string Url = "http://urbankz.ddns.net:1000";
        public string User = "", Pass = "", Player = "", LastPath = "", Sort = "0a", ViewMode = "d";
        public bool Saved;

        static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WebDavPlayer"); } }
        static string FilePath { get { return Path.Combine(Dir, "settings.bin"); } }
        static string G(string[] a, int i) { return i < a.Length ? a[i] : ""; }

        public static Cfg Load()
        {
            var c = new Cfg();
            try
            {
                if (File.Exists(FilePath))
                {
                    var t = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.CurrentUser));
                    var l = t.Split('\n');
                    c.Url = G(l, 0); c.User = G(l, 1); c.Pass = G(l, 2); c.Player = G(l, 3); c.LastPath = G(l, 4);
                    if (G(l, 5).Length == 2) c.Sort = G(l, 5);
                    if (G(l, 6) == "t") c.ViewMode = "t";
                    c.Saved = c.Url.Length > 0;
                }
            }
            catch { }
            if (c.Url.Length == 0) c.Url = "http://urbankz.ddns.net:1000";
            return c;
        }

        public void Save()
        {
            Directory.CreateDirectory(Dir);
            var t = string.Join("\n", new[] { Url, User, Pass, Player, LastPath, Sort, ViewMode });
            File.WriteAllBytes(FilePath, ProtectedData.Protect(Encoding.UTF8.GetBytes(t), null, DataProtectionScope.CurrentUser));
            Saved = true;
        }
    }

    // ---------- WebDAV ----------
    class Item
    {
        public string Name, Full;
        public bool IsDir;
        public long Size;
        public DateTime? Modified;
        public int Kind, ThumbIdx = -1, QueuedGen = -1;
        public bool Thumbable;
        public ListViewItem LI;
    }

    class Dav
    {
        public readonly string Origin, Root, Host;
        readonly string auth;

        public Dav(string url, string user, string pass)
        {
            var u = new Uri(url);
            Origin = u.GetLeftPart(UriPartial.Authority);
            Root = Uri.UnescapeDataString(u.AbsolutePath);
            if (!Root.EndsWith("/")) Root += "/";
            Host = u.Host;
            auth = string.IsNullOrEmpty(user) ? null : "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + pass));
        }

        public static string Esc(string p)
        {
            return string.Join("/", p.Split('/').Select(s => Uri.EscapeDataString(s)));
        }

        public HttpWebRequest Req(string rawPath, string method)
        {
            var r = (HttpWebRequest)WebRequest.Create(Origin + rawPath);
            r.Method = method;
            r.UserAgent = "WebDavPlayer";
            if (auth != null) r.Headers["Authorization"] = auth;
            return r;
        }

        const string Body = "<?xml version=\"1.0\" encoding=\"utf-8\"?><d:propfind xmlns:d=\"DAV:\"><d:prop><d:resourcetype/><d:getcontentlength/><d:getlastmodified/></d:prop></d:propfind>";

        public async Task<List<Item>> List(string path)
        {
            var r = Req(Esc(path), "PROPFIND");
            r.Headers["Depth"] = "1";
            r.ContentType = "application/xml";
            var body = Encoding.UTF8.GetBytes(Body);
            r.ContentLength = body.Length;
            string xml;
            var cts = new CancellationTokenSource(12000);
            try
            {
                using (cts.Token.Register(() => r.Abort()))
                {
                    using (var s = await r.GetRequestStreamAsync()) await s.WriteAsync(body, 0, body.Length);
                    using (var resp = await r.GetResponseAsync())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                        xml = await sr.ReadToEndAsync();
                }
            }
            catch (WebException) when (cts.IsCancellationRequested) { throw new Exception("сервер не отвечает"); }

            XDocument doc;
            try { doc = XDocument.Parse(xml); }
            catch (XmlException) { throw new Exception("сервер ответил не по протоколу WebDAV"); }

            XNamespace D = "DAV:";
            var self = path.TrimEnd('/');
            var list = new List<Item>();
            foreach (var rs in doc.Descendants(D + "response"))
            {
                var href = (string)rs.Element(D + "href");
                if (string.IsNullOrEmpty(href)) continue;
                string p;
                try
                {
                    p = href.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? new Uri(href).AbsolutePath : (href.StartsWith("/") ? href : "/" + href);
                    p = Uri.UnescapeDataString(p);
                }
                catch { continue; }
                var t = p.TrimEnd('/');
                if (t == self) continue;
                var ps = rs.Elements(D + "propstat").FirstOrDefault(x => ((string)x.Element(D + "status") ?? "").Contains(" 200"))
                         ?? rs.Elements(D + "propstat").FirstOrDefault();
                var pr = ps == null ? null : ps.Element(D + "prop");
                bool dir = p.EndsWith("/") || (pr != null && pr.Element(D + "resourcetype") != null && pr.Element(D + "resourcetype").Element(D + "collection") != null);
                long size = 0;
                DateTime? mod = null;
                if (pr != null)
                {
                    long.TryParse((string)pr.Element(D + "getcontentlength"), out size);
                    DateTimeOffset dto;
                    if (DateTimeOffset.TryParse((string)pr.Element(D + "getlastmodified"), CultureInfo.InvariantCulture, DateTimeStyles.None, out dto))
                        mod = dto.LocalDateTime;
                }
                var name = t.Substring(t.LastIndexOf('/') + 1);
                if (name.Length == 0) continue;
                list.Add(new Item { Name = name, Full = t + (dir ? "/" : ""), IsDir = dir, Size = size, Modified = mod });
            }
            return list;
        }
    }

    // ---------- локальный прокси: плеер ходит на 127.0.0.1, прокси добавляет пароль и поддерживает перемотку ----------
    class Proxy
    {
        readonly HttpListener l = new HttpListener();
        readonly Dav dav;
        readonly string token = Guid.NewGuid().ToString("N");
        readonly int port;
        int active;
        public int Active { get { return Thread.VolatileRead(ref active); } }

        public Proxy(Dav d)
        {
            dav = d;
            var tl = new TcpListener(IPAddress.Loopback, 0);
            tl.Start();
            port = ((IPEndPoint)tl.LocalEndpoint).Port;
            tl.Stop();
            l.Prefixes.Add("http://127.0.0.1:" + port + "/");
            l.Start();
            Task.Run(() => Loop());
        }

        public string UrlFor(string fullPath) { return "http://127.0.0.1:" + port + "/" + token + Dav.Esc(fullPath); }
        public void Stop() { try { l.Close(); } catch { } }

        async Task Loop()
        {
            while (l.IsListening)
            {
                HttpListenerContext c;
                try { c = await l.GetContextAsync(); } catch { break; }
                var cc = c;
                Task.Run(() => Handle(cc));
            }
        }

        static void ApplyRange(HttpWebRequest r, string h)
        {
            if (h == null || !h.StartsWith("bytes=")) return;
            var spec = h.Substring(6).Split(',')[0].Trim();
            int i = spec.IndexOf('-');
            if (i < 0) return;
            string a = spec.Substring(0, i), b = spec.Substring(i + 1);
            long x, y;
            if (a.Length == 0) { if (long.TryParse(b, out y)) r.AddRange(-y); }
            else if (long.TryParse(a, out x))
            {
                if (b.Length > 0 && long.TryParse(b, out y)) r.AddRange(x, y); else r.AddRange(x);
            }
        }

        void Handle(HttpListenerContext c)
        {
            Interlocked.Increment(ref active);
            HttpWebResponse resp = null;
            try
            {
                var raw = c.Request.RawUrl;
                var pre = "/" + token + "/";
                if (!raw.StartsWith(pre)) { c.Response.StatusCode = 404; return; }
                var rel = raw.Substring(pre.Length - 1);
                int q = rel.IndexOf('?');
                if (q >= 0) rel = rel.Substring(0, q);
                var m = c.Request.HttpMethod;
                if (m != "GET" && m != "HEAD") { c.Response.StatusCode = 405; return; }

                var r = dav.Req(rel, m);
                r.Timeout = 20000;
                r.ReadWriteTimeout = 60000;
                r.AllowReadStreamBuffering = false;
                ApplyRange(r, c.Request.Headers["Range"]);
                try { resp = (HttpWebResponse)r.GetResponse(); }
                catch (WebException ex)
                {
                    resp = ex.Response as HttpWebResponse;
                    if (resp == null) { c.Response.StatusCode = 502; return; }
                }

                var o = c.Response;
                o.StatusCode = (int)resp.StatusCode;
                if (!string.IsNullOrEmpty(resp.ContentType)) o.ContentType = resp.ContentType;
                var cr = resp.Headers["Content-Range"];
                if (cr != null) o.AddHeader("Content-Range", cr);
                o.AddHeader("Accept-Ranges", "bytes");
                if (resp.ContentLength >= 0) o.ContentLength64 = resp.ContentLength;
                if (m == "HEAD") return;

                using (var s = resp.GetResponseStream())
                {
                    var buf = new byte[256 * 1024];
                    int n;
                    var os = o.OutputStream;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0) os.Write(buf, 0, n);
                }
            }
            catch { }
            finally
            {
                try { c.Response.Close(); } catch { }
                if (resp != null) resp.Close();
                Interlocked.Decrement(ref active);
            }
        }
    }

    // ---------- окно настроек ----------
    class SettingsForm : Form
    {
        readonly TextBox tUrl = new TextBox(), tUser = new TextBox(), tPass = new TextBox(), tPlayer = new TextBox();
        readonly Cfg cfg;

        public SettingsForm(Cfg c)
        {
            cfg = c;
            Text = "Подключение";
            Font = new Font("Segoe UI", 10f);
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;

            tUrl.Text = c.Url; tUser.Text = c.User; tPass.Text = c.Pass; tPlayer.Text = c.Player;
            tPass.UseSystemPasswordChar = true;
            tUrl.Width = 340;

            var t = new TableLayoutPanel { AutoSize = true, ColumnCount = 3, Padding = new Padding(14), Dock = DockStyle.Fill };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Row(t, 0, "Адрес", tUrl);
            Row(t, 1, "Логин", tUser);
            Row(t, 2, "Пароль", tPass);
            Row(t, 3, "Плеер", tPlayer);
            var browse = new Button { Text = "…", AutoSize = true, Margin = new Padding(4, 3, 0, 3) };
            browse.Click += (s, e) =>
            {
                using (var d = new OpenFileDialog { Filter = "Программы|*.exe", Title = "Выберите плеер" })
                    if (d.ShowDialog(this) == DialogResult.OK) tPlayer.Text = d.FileName;
            };
            t.Controls.Add(browse, 2, 3);
            var hint = new Label { AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(0, 4, 0, 8), Text = "Плеер пустой — найти автоматически (VLC, mpv, PotPlayer, MPC)" };
            t.Controls.Add(hint, 0, 4); t.SetColumnSpan(hint, 3);

            var ok = new Button { Text = "Подключиться", AutoSize = true, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
            var fl = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0) };
            fl.Controls.Add(cancel); fl.Controls.Add(ok);
            t.Controls.Add(fl, 0, 5); t.SetColumnSpan(fl, 3);
            Controls.Add(t);
            AcceptButton = ok; CancelButton = cancel;

            ok.Click += (s, e) =>
            {
                if (tUrl.Text.Trim().Length == 0) { DialogResult = DialogResult.None; return; }
                cfg.Url = tUrl.Text.Trim(); cfg.User = tUser.Text; cfg.Pass = tPass.Text; cfg.Player = tPlayer.Text.Trim();
            };
        }

        static void Row(TableLayoutPanel t, int r, string label, Control c)
        {
            t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 12, 6) }, 0, r);
            c.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            c.Margin = new Padding(0, 4, 0, 4);
            t.Controls.Add(c, 1, r);
        }
    }

    // ---------- главное окно ----------
    class MainForm : Form
    {
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int StrCmpLogicalW(string a, string b);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr h, string app, string ids);
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int m, IntPtr w, IntPtr l);

        static readonly Comparer<string> NatCmp = Comparer<string>.Create((a, b) => StrCmpLogicalW(a, b));
        static readonly HashSet<string> Media = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v", ".mpg", ".mpeg", ".ts", ".m2ts", ".mts",
            ".vob", ".3gp", ".ogv", ".divx", ".rmvb", ".mp3", ".flac", ".m4a", ".aac", ".ogg", ".wav", ".opus", ".wma"
        };
        static readonly HashSet<string> Audio = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".flac", ".m4a", ".aac", ".ogg", ".wav", ".opus", ".wma"
        };

        readonly Cfg cfg = Cfg.Load();
        Dav dav; Proxy proxy; string cur = "/"; int nav; bool closePending;
        readonly ListView lv = new ListView();
        readonly TextBox pathBox = new TextBox();
        readonly Button btnUp = new Button(), btnRef = new Button(), btnSet = new Button(), btnView = new Button();
        readonly Label status = new Label();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 2000 };
        readonly ImageList il = new ImageList { ColorDepth = ColorDepth.Depth32Bit };
        readonly ImageList ilBig = new ImageList { ColorDepth = ColorDepth.Depth32Bit };
        readonly SemaphoreSlim sem = new SemaphoreSlim(3);
        Bitmap[] big;
        List<Item> curItems;
        int sortCol, thumbGen;
        bool sortAsc, thumbs;
        string ffmpeg;
        static readonly string ThumbDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WebDavPlayer", "thumbs");

        public MainForm()
        {
            Text = "WebDAV Player";
            Font = new Font("Segoe UI", 10f);
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(820, 560);
            MinimumSize = new Size(480, 320);
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            sortCol = Math.Min(2, Math.Max(0, cfg.Sort[0] - (char)48)); sortAsc = cfg.Sort[1] == (char)97; thumbs = cfg.ViewMode == "t";
            ffmpeg = FindFfmpeg();
            Task.Run(() => TrimCache());

            il.ImageSize = new Size(Dpi.S(16), Dpi.S(16));
            ilBig.ImageSize = new Size(Dpi.S(160), Dpi.S(90));
            for (int k = 0; k < 3; k++) il.Images.Add(Ico(k, Dpi.S(16)));
            big = new[] { BigIco(0), BigIco(1), BigIco(2) };
            foreach (var b in big) ilBig.Images.Add(b);

            lv.Dock = DockStyle.Fill; lv.Margin = new Padding(0);
            lv.View = thumbs ? View.LargeIcon : View.Details; lv.LargeImageList = ilBig; lv.ShowItemToolTips = true; lv.FullRowSelect = true; lv.HideSelection = false; lv.MultiSelect = false;
            lv.SmallImageList = il; lv.BorderStyle = BorderStyle.None;
            lv.Columns.Add("Имя", Dpi.S(470));
            lv.Columns.Add("Размер", Dpi.S(90), HorizontalAlignment.Right);
            lv.Columns.Add("Изменён", Dpi.S(140));
            lv.HandleCreated += (s, e) => { SetWindowTheme(lv.Handle, "explorer", null); Spacing(); };
            lv.ColumnClick += (s, e) => SetSort(e.Column);
            lv.ItemActivate += (s, e) => OpenSelected(false);
            lv.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Back) { e.Handled = true; var _ = Up(); }
                else if (e.KeyCode == Keys.F5) { e.Handled = true; var _ = Navigate(cur); }
            };
            var cm = new ContextMenuStrip();
            cm.Items.Add("Открыть в плеере", null, (s, e) => OpenSelected(true));
            cm.Items.Add("Обновить", null, (s, e) => { var _ = Navigate(cur); });
            cm.Items.Add(new ToolStripSeparator());
            cm.Items.Add("Сортировать по имени", null, (s, e) => SetSort(0));
            cm.Items.Add("Сортировать по размеру", null, (s, e) => SetSort(1));
            cm.Items.Add("Сортировать по дате", null, (s, e) => SetSort(2));
            cm.Opening += (s, e) => cm.Items[0].Enabled = lv.SelectedItems.Count > 0 && !((Item)lv.SelectedItems[0].Tag).IsDir;
            lv.ContextMenuStrip = cm;

            Style(btnUp, "↑"); Style(btnRef, "↻"); Style(btnSet, "⚙"); Style(btnView, thumbs ? "☰" : "▦");
            btnView.Click += (s, e) => SetView(!thumbs);
            btnUp.Click += async (s, e) => await Up();
            btnRef.Click += async (s, e) => await Navigate(cur);
            btnSet.Click += async (s, e) => await Settings(false);

            pathBox.ReadOnly = true; pathBox.Anchor = AnchorStyles.Left | AnchorStyles.Right; pathBox.Margin = new Padding(4, 0, 4, 0);
            pathBox.BackColor = SystemColors.Window;

            var top = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, Margin = new Padding(0) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 44));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 44));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 44));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 44));
            top.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            top.Controls.Add(btnUp, 0, 0); top.Controls.Add(pathBox, 1, 0);
            top.Controls.Add(btnView, 2, 0); top.Controls.Add(btnRef, 3, 0); top.Controls.Add(btnSet, 4, 0);

            status.Dock = DockStyle.Fill; status.TextAlign = ContentAlignment.MiddleLeft;
            status.Padding = new Padding(6, 0, 0, 0); status.ForeColor = Color.DimGray; status.Margin = new Padding(0);

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = new Padding(0) };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            root.Controls.Add(top, 0, 0); root.Controls.Add(lv, 0, 1); root.Controls.Add(status, 0, 2);
            Controls.Add(root);

            btnUp.Enabled = false;
            timer.Tick += (s, e) =>
            {
                if (proxy == null || proxy.Active == 0) { timer.Stop(); Close(); }
            };
            Resize += (s, e) =>
            {
                if (WindowState != FormWindowState.Minimized) { closePending = false; timer.Stop(); }
            };
            Shown += async (s, e) =>
            {
                try { if (!cfg.Saved) await Settings(true); else await Connect(); }
                catch (Exception ex) { SetStatus("Ошибка: " + ex.Message); }
            };
        }

        static void Style(Button b, string text)
        {
            b.Text = text; b.Dock = DockStyle.Fill; b.Margin = new Padding(4);
            b.Font = new Font("Segoe UI Symbol", 11f);
        }

        static Bitmap Ico(int k, int n)
        {
            var b = new Bitmap(n, n);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                float u = n / 16f;
                if (k == 0)
                {
                    g.FillRectangle(new SolidBrush(Color.FromArgb(240, 190, 70)), 1 * u, 2.5f * u, 6 * u, 3 * u);
                    g.FillRectangle(new SolidBrush(Color.FromArgb(255, 214, 102)), 1 * u, 4 * u, 14 * u, 10 * u);
                }
                else if (k == 1)
                {
                    g.FillRectangle(Brushes.White, 3 * u, 1 * u, 10 * u, 14 * u);
                    g.DrawRectangle(Pens.Gray, 3 * u, 1 * u, 10 * u, 14 * u);
                }
                else
                {
                    g.FillRectangle(new SolidBrush(Color.FromArgb(52, 120, 246)), 1 * u, 3 * u, 14 * u, 10 * u);
                    g.FillPolygon(Brushes.White, new[] { new PointF(6.5f * u, 5.5f * u), new PointF(6.5f * u, 10.5f * u), new PointF(10.5f * u, 8 * u) });
                }
            }
            return b;
        }

        void SetStatus(string s) { status.Text = s; }

        static string Fmt(long s)
        {
            string[] u = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
            double d = s; int i = 0;
            while (d >= 1024 && i < 4) { d /= 1024; i++; }
            return i == 0 ? s + " Б" : d.ToString("0.#", CultureInfo.CurrentCulture) + " " + u[i];
        }

        static string Describe(Exception ex)
        {
            var we = ex as WebException;
            if (we != null)
            {
                var hr = we.Response as HttpWebResponse;
                if (hr != null)
                {
                    if (hr.StatusCode == HttpStatusCode.Unauthorized) return "неверный логин или пароль";
                    if (hr.StatusCode == HttpStatusCode.NotFound) return "путь не найден";
                    return "HTTP " + (int)hr.StatusCode + " " + hr.StatusDescription;
                }
                switch (we.Status)
                {
                    case WebExceptionStatus.NameResolutionFailure: return "адрес не найден";
                    case WebExceptionStatus.ConnectFailure: return "нет соединения с сервером";
                    case WebExceptionStatus.Timeout: return "сервер не отвечает";
                    case WebExceptionStatus.TrustFailure:
                    case WebExceptionStatus.SecureChannelFailure: return "ошибка TLS (http или https?)";
                }
            }
            return ex.Message;
        }

        static bool IsAuth(Exception ex)
        {
            var we = ex as WebException;
            var hr = we == null ? null : we.Response as HttpWebResponse;
            return hr != null && hr.StatusCode == HttpStatusCode.Unauthorized;
        }

        async Task Settings(bool first)
        {
            using (var d = new SettingsForm(cfg))
            {
                if (d.ShowDialog(this) == DialogResult.OK) { cfg.Save(); await Connect(); }
                else if (first && dav == null) Close();
            }
        }

        async Task Connect()
        {
            SetStatus("Подключение…");
            var url = cfg.Url.Trim();
            var cands = url.Contains("://") ? new[] { url } : new[] { "http://" + url, "https://" + url };
            Exception last = null;
            foreach (var c in cands)
            {
                try
                {
                    var d = new Dav(c, cfg.User, cfg.Pass);
                    Program.TrustHost = d.Host;
                    string start = d.Root;
                    if (!string.IsNullOrEmpty(cfg.LastPath) && cfg.LastPath.StartsWith(d.Root)) start = cfg.LastPath;
                    List<Item> items = null;
                    try { items = await d.List(start); }
                    catch (Exception) { if (start == d.Root) throw; start = d.Root; }
                    if (items == null) items = await d.List(start);

                    if (proxy != null) proxy.Stop();
                    dav = d; proxy = new Proxy(d);
                    if (cfg.Url != c) { cfg.Url = c; cfg.Save(); }
                    Text = "WebDAV Player — " + new Uri(d.Origin).Authority;
                    Fill(start, items, null);
                    return;
                }
                catch (Exception ex) { last = ex; if (IsAuth(ex)) break; }
            }
            SetStatus("Ошибка: " + Describe(last) + "  (⚙ — настройки)");
        }

        async Task Navigate(string path, string select = null)
        {
            if (dav == null) return;
            int my = ++nav;
            SetStatus("Загрузка…");
            try
            {
                var items = await dav.List(path);
                if (my != nav) return;
                Fill(path, items, select);
            }
            catch (Exception ex) { if (my == nav) SetStatus("Ошибка: " + Describe(ex)); }
        }

        static Bitmap BigIco(int k)
        {
            int w = Dpi.S(160), h = Dpi.S(90), n = Dpi.S(48);
            var bm = new Bitmap(w, h);
            using (var g = Graphics.FromImage(bm))
            using (var ic = Ico(k, n))
                g.DrawImage(ic, (w - n) / 2, (h - n) / 2, n, n);
            return bm;
        }

        void Fill(string path, List<Item> items, string select)
        {
            cur = path; cfg.LastPath = path;
            try { cfg.Save(); } catch { }
            pathBox.Text = path;
            btnUp.Enabled = path.TrimEnd('/') != dav.Root.TrimEnd('/');
            foreach (var i in items)
            {
                var ext = Path.GetExtension(i.Name);
                i.Kind = i.IsDir ? 0 : (Media.Contains(ext) ? 2 : 1);
                i.Thumbable = !i.IsDir && Media.Contains(ext) && !Audio.Contains(ext);
            }
            curItems = items;
            thumbGen++;
            lv.Items.Clear();
            ilBig.Images.Clear();
            foreach (var b in big) ilBig.Images.Add(b);
            Render(select);
        }

        IEnumerable<Item> Sorted(List<Item> items)
        {
            var q = items.OrderByDescending(i => i.IsDir);
            if (sortCol == 1)
                return (sortAsc ? q.ThenBy(i => i.Size) : q.ThenByDescending(i => i.Size)).ThenBy(i => i.Name, NatCmp);
            if (sortCol == 2)
                return (sortAsc ? q.ThenBy(i => i.Modified ?? DateTime.MinValue) : q.ThenByDescending(i => i.Modified ?? DateTime.MinValue)).ThenBy(i => i.Name, NatCmp);
            return sortAsc ? q.ThenBy(i => i.Name, NatCmp) : q.ThenByDescending(i => i.Name, NatCmp);
        }

        int IconIdx(Item i) { return thumbs && i.ThumbIdx >= 0 ? i.ThumbIdx : i.Kind; }
        void ApplyIcon(Item i) { if (i.LI != null) i.LI.ImageIndex = IconIdx(i); }

        void Render(string select)
        {
            var sorted = Sorted(curItems).ToList();
            lv.BeginUpdate();
            lv.Items.Clear();
            foreach (var i in sorted)
            {
                var li = new ListViewItem(i.Name, IconIdx(i));
                li.SubItems.Add(i.IsDir ? "" : Fmt(i.Size));
                li.SubItems.Add(i.Modified.HasValue ? i.Modified.Value.ToString("dd.MM.yyyy HH:mm") : "");
                li.Tag = i;
                i.LI = li;
                lv.Items.Add(li);
            }
            lv.EndUpdate();
            ListViewItem sel = null;
            if (select != null) sel = lv.Items.Cast<ListViewItem>().FirstOrDefault(x => ((Item)x.Tag).Name == select);
            if (sel == null && lv.Items.Count > 0) sel = lv.Items[0];
            if (sel != null) { sel.Selected = true; sel.Focused = true; sel.EnsureVisible(); }
            lv.Focus();
            UpdateHeaders();
            SetStatus(sorted.Count(i => i.IsDir) + " папок, " + sorted.Count(i => !i.IsDir) + " файлов");
            StartThumbs();
        }

        void UpdateHeaders()
        {
            string[] n = { "Имя", "Размер", "Изменён" };
            for (int i = 0; i < 3; i++) lv.Columns[i].Text = n[i] + (i == sortCol ? (sortAsc ? "  ▲" : "  ▼") : "");
        }

        void SetSort(int col)
        {
            if (curItems == null) return;
            if (col == sortCol) sortAsc = !sortAsc; else { sortCol = col; sortAsc = col == 0; }
            cfg.Sort = sortCol + (sortAsc ? "a" : "d");
            try { cfg.Save(); } catch { }
            Render(lv.SelectedItems.Count > 0 ? ((Item)lv.SelectedItems[0].Tag).Name : null);
        }

        void Spacing()
        {
            if (!lv.IsHandleCreated) return;
            int cx = Dpi.S(160) + Dpi.S(24), cy = Dpi.S(90) + Dpi.S(54);
            SendMessage(lv.Handle, 0x1035, IntPtr.Zero, (IntPtr)((cy << 16) | (cx & 0xFFFF)));
        }

        void SetView(bool t)
        {
            thumbs = t; cfg.ViewMode = t ? "t" : "d";
            try { cfg.Save(); } catch { }
            btnView.Text = t ? "☰" : "▦";
            lv.View = t ? View.LargeIcon : View.Details;
            Spacing();
            if (curItems != null) foreach (var i in curItems) ApplyIcon(i);
            if (t && ffmpeg == null) SetStatus("Для миниатюр нужен ffmpeg.exe: положите рядом с программой или установите: winget install Gyan.FFmpeg");
            StartThumbs();
            lv.Focus();
        }

        // кэш миниатюр: при старте удаляем самые старые, если больше 200 МБ
        static void TrimCache()
        {
            try
            {
                if (!Directory.Exists(ThumbDir)) return;
                var files = new DirectoryInfo(ThumbDir).GetFiles("*.jpg").OrderBy(f => f.LastWriteTimeUtc).ToList();
                long total = files.Sum(f => f.Length);
                if (total <= 200L * 1024 * 1024) return;
                foreach (var f in files)
                {
                    if (total <= 150L * 1024 * 1024) break;
                    try { total -= f.Length; f.Delete(); } catch { }
                }
            }
            catch { }
        }

        // ---------- миниатюры (через ffmpeg, читает только нужные куски файла) ----------
        static string FindFfmpeg()
        {
            try
            {
                var l = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");
                if (File.Exists(l)) return l;
            }
            catch { }
            foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try { var f = Path.Combine(d.Trim().Trim('"'), "ffmpeg.exe"); if (File.Exists(f)) return f; } catch { }
            }
            return null;
        }

        void StartThumbs()
        {
            if (!thumbs || ffmpeg == null || proxy == null || curItems == null) return;
            int gen = thumbGen;
            foreach (var it in lv.Items.Cast<ListViewItem>().Select(x => (Item)x.Tag).ToList())
            {
                if (!it.Thumbable || it.ThumbIdx >= 0 || it.QueuedGen == gen) continue;
                it.QueuedGen = gen;
                var item = it; var url = proxy.UrlFor(it.Full);
                Task.Run(() => LoadThumb(item, url, gen));
            }
        }

        string ThumbKey(Item it, int w)
        {
            using (var sha = SHA1.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(
                    dav.Origin + it.Full + "|" + it.Size + "|" + (it.Modified.HasValue ? it.Modified.Value.Ticks : 0) + "|" + w))).Replace("-", "");
        }

        async Task LoadThumb(Item it, string url, int gen)
        {
            await sem.WaitAsync();
            try
            {
                if (gen != thumbGen) return;
                int W = Dpi.S(160), H = Dpi.S(90);
                var file = Path.Combine(ThumbDir, ThumbKey(it, W) + ".jpg");
                byte[] data = null;
                if (File.Exists(file)) data = File.ReadAllBytes(file);
                else
                {
                    data = RunFfmpeg(url, W, H, 10);
                    if (data == null || data.Length == 0) data = RunFfmpeg(url, W, H, 0);
                    if (data != null && data.Length > 0)
                    {
                        try { Directory.CreateDirectory(ThumbDir); File.WriteAllBytes(file, data); } catch { }
                    }
                }
                if (data == null || data.Length == 0 || gen != thumbGen) return;
                Bitmap img;
                using (var ms = new MemoryStream(data))
                using (var im = Image.FromStream(ms)) img = new Bitmap(im);
                BeginInvoke((Action)(() =>
                {
                    if (gen != thumbGen) { img.Dispose(); return; }
                    it.ThumbIdx = ilBig.Images.Count;
                    ilBig.Images.Add(img);
                    img.Dispose();
                    ApplyIcon(it);
                }));
            }
            catch { }
            finally { sem.Release(); }
        }

        byte[] RunFfmpeg(string url, int w, int h, int ss)
        {
            var args = "-hide_banner -loglevel error " + (ss > 0 ? "-ss " + ss + " " : "") + "-i \"" + url + "\" -an -sn -frames:v 1 -vf \"scale=" +
                       w + ":" + h + ":force_original_aspect_ratio=decrease,pad=" + w + ":" + h + ":(ow-iw)/2:(oh-ih)/2,format=yuvj420p\" -f image2pipe -c:v mjpeg -q:v 4 -";
            var psi = new ProcessStartInfo(ffmpeg, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using (var p = Process.Start(psi))
            {
                var ms = new MemoryStream();
                var rd = p.StandardOutput.BaseStream.CopyToAsync(ms);
                if (!rd.Wait(25000)) { try { p.Kill(); } catch { } return null; }
                p.WaitForExit(2000);
                return ms.ToArray();
            }
        }

        async Task Up()
        {
            if (!btnUp.Enabled) return;
            var t = cur.TrimEnd('/');
            int k = t.LastIndexOf('/');
            await Navigate(t.Substring(0, k + 1), t.Substring(k + 1));
        }

        void OpenSelected(bool force)
        {
            if (lv.SelectedItems.Count == 0) return;
            var it = (Item)lv.SelectedItems[0].Tag;
            if (it.IsDir) { var _ = Navigate(it.Full); return; }
            Play(it, force);
        }

        static string AutoPlayer()
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                   pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                   la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                   home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var c = new[]
            {
                Path.Combine(pf, @"VideoLAN\VLC\vlc.exe"), Path.Combine(pf86, @"VideoLAN\VLC\vlc.exe"),
                Path.Combine(pf, @"mpv\mpv.exe"), Path.Combine(la, @"Programs\mpv\mpv.exe"),
                Path.Combine(home, @"scoop\apps\mpv\current\mpv.exe"),
                Path.Combine(pf, @"DAUM\PotPlayer\PotPlayerMini64.exe"), Path.Combine(pf86, @"DAUM\PotPlayer\PotPlayerMini.exe"),
                Path.Combine(pf, @"MPC-HC\mpc-hc64.exe"), Path.Combine(pf86, @"MPC-HC\mpc-hc.exe"),
                Path.Combine(pf, @"MPC-BE x64\mpc-be64.exe"),
                Path.Combine(pf, @"K-Lite Codec Pack\MPC-HC64\mpc-hc64.exe"), Path.Combine(pf86, @"K-Lite Codec Pack\MPC-HC64\mpc-hc64.exe")
            };
            return c.FirstOrDefault(File.Exists);
        }

        void Play(Item it, bool force)
        {
            if (proxy == null) return;
            if (!force && !Media.Contains(Path.GetExtension(it.Name)))
            {
                SetStatus("Не видео/аудио. Правый клик → «Открыть в плеере»");
                return;
            }
            var url = proxy.UrlFor(it.Full);
            var exe = !string.IsNullOrEmpty(cfg.Player) && File.Exists(cfg.Player) ? cfg.Player : AutoPlayer();
            try
            {
                if (exe != null)
                {
                    Process.Start(new ProcessStartInfo(exe, "\"" + url + "\"") { UseShellExecute = false });
                    SetStatus("Играет: " + it.Name);
                }
                else
                {
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                    SetStatus("Плеер не найден — открыто в браузере. Укажите плеер в настройках (⚙)");
                }
            }
            catch (Exception ex) { SetStatus("Не удалось запустить плеер: " + ex.Message); }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // пока идёт воспроизведение — не закрываемся, а сворачиваемся; закроемся сами после остановки
            if (e.CloseReason == CloseReason.UserClosing && !closePending && proxy != null && proxy.Active > 0)
            {
                e.Cancel = true;
                closePending = true;
                WindowState = FormWindowState.Minimized;
                timer.Start();
                return;
            }
            base.OnFormClosing(e);
            if (!e.Cancel && proxy != null) proxy.Stop();
        }
    }
}
