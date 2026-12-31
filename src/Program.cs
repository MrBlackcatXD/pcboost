using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Compression;
using System.Management;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CleanPCFull
{
    delegate void ProgressCb(int percent, string label);

    static class Program
    {
        [STAThread]
        static void Main()
        {
            try
            {
                Directory.CreateDirectory(Setup.DataDir);
                System.Runtime.ProfileOptimization.SetProfileRoot(Setup.DataDir);
                System.Runtime.ProfileOptimization.StartProfile("startup.prof");
            }
            catch { }
            Settings.Load();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object snd, ThreadExceptionEventArgs ev) { ReportCrash(ev.Exception); };
            try
            {
                if (Setup.NeedRun())
                    using (SetupForm sf = new SetupForm()) sf.ShowDialog();
            }
            catch { }
            try { Application.Run(new MainForm()); }
            catch (Exception ex) { ReportCrash(ex); }
        }

        static void ReportCrash(Exception ex)
        {
            string text = ex.ToString();
            try { File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "error.log"), text); } catch { }
            try { LocMsg.Show("Ошибка в программе:\r\n\r\n" + text, "PC Boost", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
        }
    }

    class CleanTask
    {
        public string Key;
        public string Name;
        public int Weight;
        public Action<int, int, string, ProgressCb> Run;
    }

    static class Fs
    {
        public static long Files, Bytes;

        public static List<string> Kids(IEnumerable<string> dirs, string pattern)
        {
            List<string> res = new List<string>();
            foreach (string d in dirs)
            {
                try
                {
                    if (Directory.Exists(d))
                        res.AddRange(Directory.GetFileSystemEntries(d, pattern));
                }
                catch { }
            }
            return res;
        }

        public static void DeleteTree(string p)
        {
            try
            {
                if (Directory.Exists(p))
                {
                    FileAttributes at = File.GetAttributes(p);
                    if ((at & FileAttributes.ReparsePoint) != 0)
                    {
                        Directory.Delete(p, false);
                        return;
                    }
                    foreach (string f in Directory.GetFiles(p))
                    {
                        try
                        {
                            long len = new FileInfo(f).Length;
                            File.SetAttributes(f, FileAttributes.Normal);
                            File.Delete(f);
                            Files++; Bytes += len;
                        }
                        catch { }
                    }
                    foreach (string d in Directory.GetDirectories(p)) DeleteTree(d);
                    try { Directory.Delete(p, false); } catch { }
                }
                else if (File.Exists(p))
                {
                    long len = new FileInfo(p).Length;
                    File.SetAttributes(p, FileAttributes.Normal);
                    File.Delete(p);
                    Files++; Bytes += len;
                }
            }
            catch { }
        }

        public static void ClearItems(List<string> items, int s, int e, string label, ProgressCb cb)
        {
            int n = items.Count;
            cb(s, label);
            for (int i = 0; i < n; i++)
            {
                DeleteTree(items[i]);
                cb(s + (e - s) * (i + 1) / n, label);
            }
            cb(e, label);
        }

        public static string Fmt(double x)
        {
            double a = Math.Abs(x);
            if (a >= 1073741824.0) return string.Format("{0:N2} ГБ", x / 1073741824.0);
            if (a >= 1048576.0) return string.Format("{0:N2} МБ", x / 1048576.0);
            return string.Format("{0:N0} КБ", x / 1024.0);
        }

        public static long FreeSpace()
        {
            string root = Path.GetPathRoot(Environment.SystemDirectory);
            return new DriveInfo(root).AvailableFreeSpace;
        }

        public static void RunHidden(string file, string args, bool wait)
        {
            ProcessStartInfo psi = new ProcessStartInfo(file, args);
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.UseShellExecute = false;
            using (Process p = Process.Start(psi))
            {
                if (wait && p != null) p.WaitForExit();
            }
        }
    }

    static class Cleaner
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHEmptyRecycleBin(IntPtr hwnd, string root, uint flags);

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        struct RbInfo
        {
            public int cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHQueryRecycleBin(string root, ref RbInfo info);

        public static long LastFreed;

        static string Local { get { return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } }
        static string ProgData { get { return Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData); } }
        static string Win { get { return Environment.GetFolderPath(Environment.SpecialFolder.Windows); } }
        static string UserTemp { get { return Path.GetTempPath(); } }

        public static List<CleanTask> All()
        {
            List<CleanTask> t = new List<CleanTask>();

            t.Add(new CleanTask { Key = "temp", Name = "Папка %temp%", Weight = 3, Run = delegate(int s, int e, string l, ProgressCb cb) {
                Fs.ClearItems(Fs.Kids(new string[] { UserTemp }, "*"), s, e, l, cb); } });

            t.Add(new CleanTask { Key = "wintemp", Name = "Windows\\Temp", Weight = 2, Run = delegate(int s, int e, string l, ProgressCb cb) {
                Fs.ClearItems(Fs.Kids(new string[] { Path.Combine(Win, "Temp") }, "*"), s, e, l, cb); } });

            t.Add(new CleanTask { Key = "cleanmgr", Name = "Очистка диска (cleanmgr)", Weight = 8, Run = delegate(int s, int e, string l, ProgressCb cb) {
                string[] keys = { "Temporary Files", "Thumbnail Cache", "Internet Cache Files", "Temporary Setup Files", "Windows Error Reporting Files", "D3D Shader Cache" };
                foreach (string k in keys)
                {
                    try
                    {
                        using (RegistryKey rk = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches\" + k, true))
                        {
                            if (rk != null) rk.SetValue("StateFlags0001", 2, RegistryValueKind.DWord);
                        }
                    }
                    catch { }
                }
                ProcessStartInfo psi = new ProcessStartInfo("cleanmgr.exe", "/sagerun:1");
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.UseShellExecute = false;
                Stopwatch sw = Stopwatch.StartNew();
                using (Process p = Process.Start(psi))
                {
                    while (p != null && !p.HasExited)
                    {
                        double frac = 1 - Math.Exp(-sw.Elapsed.TotalSeconds / 40.0);
                        cb((int)(s + (e - s - 1) * frac), l);
                        Thread.Sleep(300);
                    }
                }
                cb(e, l); } });

            t.Add(new CleanTask { Key = "wu", Name = "Кэш обновлений Windows (остановит службы на время очистки)", Weight = 3, Run = delegate(int s, int e, string l, ProgressCb cb) {
                cb(s, l);
                List<string> was = new List<string>();
                foreach (string svc in new string[] { "wuauserv", "bits" })
                {
                    try
                    {
                        using (ServiceController sc = new ServiceController(svc))
                        {
                            if (sc.Status == ServiceControllerStatus.Running)
                            {
                                was.Add(svc);
                                sc.Stop();
                                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                            }
                        }
                    }
                    catch { }
                }
                Fs.ClearItems(Fs.Kids(new string[] { Path.Combine(Win, @"SoftwareDistribution\Download") }, "*"), s, e, l, cb);
                foreach (string svc in was)
                {
                    try { using (ServiceController sc = new ServiceController(svc)) { sc.Start(); } } catch { }
                } } });

            t.Add(new CleanTask { Key = "prefetch", Name = "Prefetch", Weight = 1, Run = delegate(int s, int e, string l, ProgressCb cb) {
                Fs.ClearItems(Fs.Kids(new string[] { Path.Combine(Win, "Prefetch") }, "*"), s, e, l, cb); } });

            t.Add(new CleanTask { Key = "browsers", Name = "Кэш браузеров (Chrome, Edge, Brave, Firefox)", Weight = 3, Run = delegate(int s, int e, string l, ProgressCb cb) {
                List<string> paths = new List<string>();
                string[] roots = {
                    Path.Combine(Local, @"Google\Chrome\User Data"),
                    Path.Combine(Local, @"Microsoft\Edge\User Data"),
                    Path.Combine(Local, @"BraveSoftware\Brave-Browser\User Data") };
                foreach (string r in roots)
                {
                    try
                    {
                        if (!Directory.Exists(r)) continue;
                        foreach (string prof in Directory.GetDirectories(r))
                        {
                            string n = Path.GetFileName(prof);
                            if (n == "Default" || n.StartsWith("Profile "))
                            {
                                paths.Add(Path.Combine(prof, "Cache"));
                                paths.Add(Path.Combine(prof, "Code Cache"));
                                paths.Add(Path.Combine(prof, "GPUCache"));
                            }
                        }
                    }
                    catch { }
                }
                try
                {
                    string ff = Path.Combine(Local, @"Mozilla\Firefox\Profiles");
                    if (Directory.Exists(ff))
                        foreach (string prof in Directory.GetDirectories(ff)) paths.Add(Path.Combine(prof, "cache2"));
                }
                catch { }
                Fs.ClearItems(Fs.Kids(paths, "*"), s, e, l, cb); } });

            t.Add(new CleanTask { Key = "recycle", Name = "Корзина (необратимо)", Weight = 1, Run = delegate(int s, int e, string l, ProgressCb cb) {
                cb(s, l);
                try
                {
                    RbInfo ri = new RbInfo();
                    ri.cbSize = Marshal.SizeOf(typeof(RbInfo));
                    if (SHQueryRecycleBin(null, ref ri) == 0 && ri.i64NumItems > 0) { Fs.Files += ri.i64NumItems; Fs.Bytes += ri.i64Size; }
                }
                catch { }
                try { SHEmptyRecycleBin(IntPtr.Zero, null, 7); } catch { }
                cb(e, l); } });

            t.Add(new CleanTask { Key = "dns", Name = "Кэш DNS", Weight = 1, Run = delegate(int s, int e, string l, ProgressCb cb) {
                cb(s, l);
                try { Fs.RunHidden("ipconfig.exe", "/flushdns", true); } catch { }
                cb(e, l); } });

            t.Add(new CleanTask { Key = "store", Name = "Кэш Microsoft Store (wsreset)", Weight = 2, Run = delegate(int s, int e, string l, ProgressCb cb) {
                cb(s, l);
                try
                {
                    Fs.RunHidden("wsreset.exe", "", true);
                    Thread.Sleep(2000);
                    foreach (Process p in Process.GetProcessesByName("WinStore.App")) { try { p.Kill(); } catch { } }
                }
                catch { }
                cb(e, l); } });

            t.Add(new CleanTask { Key = "shaders", Name = "Кэш шейдеров (NVIDIA, AMD, DirectX)", Weight = 2, Run = delegate(int s, int e, string l, ProgressCb cb) {
                string[] d = {
                    Path.Combine(Local, @"NVIDIA\DXCache"), Path.Combine(Local, @"NVIDIA\GLCache"),
                    Path.Combine(Local, @"AMD\DxCache"), Path.Combine(Local, @"AMD\GLCache"),
                    Path.Combine(Local, "D3DSCache"), Path.Combine(ProgData, @"NVIDIA Corporation\NV_Cache") };
                Fs.ClearItems(Fs.Kids(d, "*"), s, e, l, cb); } });

            t.Add(new CleanTask { Key = "dumps", Name = "Отчёты об ошибках и дампы (необратимо)", Weight = 1, Run = delegate(int s, int e, string l, ProgressCb cb) {
                string[] d = {
                    Path.Combine(Local, "CrashDumps"),
                    Path.Combine(ProgData, @"Microsoft\Windows\WER\ReportQueue"),
                    Path.Combine(ProgData, @"Microsoft\Windows\WER\ReportArchive"),
                    Path.Combine(Win, "Minidump") };
                List<string> items = Fs.Kids(d, "*");
                string mem = Path.Combine(Win, "MEMORY.DMP");
                if (File.Exists(mem)) items.Add(mem);
                Fs.ClearItems(items, s, e, l, cb); } });

            t.Add(new CleanTask { Key = "thumbs", Name = "Кэш эскизов и значков", Weight = 1, Run = delegate(int s, int e, string l, ProgressCb cb) {
                string[] d = { Path.Combine(Local, @"Microsoft\Windows\Explorer") };
                List<string> items = Fs.Kids(d, "thumbcache_*.db");
                items.AddRange(Fs.Kids(d, "iconcache_*.db"));
                Fs.ClearItems(items, s, e, l, cb); } });

            return t;
        }

        public static string RunSelected(List<string> keys, ProgressCb cb)
        {
            List<CleanTask> sel = new List<CleanTask>();
            foreach (CleanTask t in All()) if (keys.Contains(t.Key)) sel.Add(t);
            if (sel.Count == 0) return "Не выбрано ни одного пункта.";
            int total = 0;
            foreach (CleanTask t in sel) total += t.Weight;
            Fs.Files = 0; Fs.Bytes = 0;
            long before = Fs.FreeSpace();
            int acc = 0;
            foreach (CleanTask t in sel)
            {
                int s = 100 * acc / total;
                acc += t.Weight;
                int e = 100 * acc / total;
                try { t.Run(s, e, t.Name, cb); } catch { }
            }
            cb(100, "Готово");
            Thread.Sleep(1000);
            long after = Fs.FreeSpace();
            long d = after - before;
            LastFreed = d > 0 ? d : 0;
            return string.Format("Выполнено пунктов: {0}\r\nСвободно до: {1}\r\nСвободно после: {2}\r\nОсвобождено: {3}\r\nФайлы, занятые программами, были пропущены.",
                sel.Count, Fs.Fmt(before), Fs.Fmt(after), d > 0 ? Fs.Fmt(d) : "0 (заметных изменений нет)");
        }
    }

    static class Net
    {
        public const string ZapDir = @"C:\zapret";
        public const string TgDir = @"C:\TgWsProxy";
        const string ZapRepo = "Flowseal/zapret-discord-youtube";
        const string TgRepo = "Flowseal/tg-ws-proxy";

        static Net()
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
        }

        class Asset { public string Name; public string Url; public string Digest; }

        static List<Asset> GetAssets(string repo, out string tag)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + repo + "/releases/latest");
            req.UserAgent = "CleanPCFull";
            string json;
            using (WebResponse r = req.GetResponse())
            using (StreamReader sr = new StreamReader(r.GetResponseStream()))
                json = sr.ReadToEnd();
            Dictionary<string, object> rel = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);
            tag = rel.ContainsKey("tag_name") ? Convert.ToString(rel["tag_name"]) : "";
            List<Asset> res = new List<Asset>();
            foreach (object o in (IEnumerable)rel["assets"])
            {
                Dictionary<string, object> d = (Dictionary<string, object>)o;
                Asset a = new Asset();
                a.Name = Convert.ToString(d["name"]);
                a.Url = Convert.ToString(d["browser_download_url"]);
                a.Digest = d.ContainsKey("digest") && d["digest"] != null ? Convert.ToString(d["digest"]) : null;
                res.Add(a);
            }
            return res;
        }

        static string Download(Asset a, string dest, int s, int e, ProgressCb cb)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(a.Url);
            req.UserAgent = "CleanPCFull";
            using (WebResponse resp = req.GetResponse())
            using (Stream input = resp.GetResponseStream())
            using (FileStream output = File.Create(dest))
            {
                long len = resp.ContentLength;
                byte[] buf = new byte[81920];
                long done = 0;
                int n;
                while ((n = input.Read(buf, 0, buf.Length)) > 0)
                {
                    output.Write(buf, 0, n);
                    done += n;
                    if (len > 0) cb(s + (int)((e - s) * done / len), "Загрузка: " + a.Name);
                }
            }
            if (a.Digest != null && a.Digest.StartsWith("sha256:"))
            {
                string want = a.Digest.Substring(7).ToLowerInvariant();
                string got;
                using (SHA256 sha = SHA256.Create())
                using (FileStream fs = File.OpenRead(dest))
                    got = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                if (got != want)
                {
                    File.Delete(dest);
                    throw new Exception("Контрольная сумма SHA-256 не совпала. Файл удалён.");
                }
                return "Контрольная сумма SHA-256 совпала.";
            }
            return "GitHub не передал контрольную сумму, проверка пропущена.";
        }

        static void CopyDir(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string f in Directory.GetFiles(src))
            {
                try { File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true); } catch { }
            }
            foreach (string d in Directory.GetDirectories(src)) CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
        }

        public static void Shortcut(string target, string name, string workDir)
        {
            try
            {
                string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string lnkPath = Path.Combine(desk, name + ".lnk");
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                object sh = Activator.CreateInstance(t);
                object lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnkPath });
                Type lt = lnk.GetType();
                lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { target });
                lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { workDir });
                lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
            }
            catch { }
        }

        public static string InstallZapret(ProgressCb cb)
        {
            string tag;
            List<Asset> assets = GetAssets(ZapRepo, out tag);
            Asset a = assets.Find(delegate(Asset x) { return x.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase); });
            if (a == null) throw new Exception("В релизе не найден zip-архив.");
            string zip = Path.Combine(Path.GetTempPath(), a.Name);
            string tmp = Path.Combine(Path.GetTempPath(), "zapret_extract");
            string hashMsg = Download(a, zip, 0, 80, cb);
            cb(82, "Распаковка...");
            if (Directory.Exists(tmp)) Fs.DeleteTree(tmp);
            ZipFile.ExtractToDirectory(zip, tmp);
            string root = tmp;
            string[] dirs = Directory.GetDirectories(tmp);
            if (dirs.Length == 1 && Directory.GetFiles(tmp).Length == 0) root = dirs[0];
            cb(90, "Копирование в " + ZapDir);
            CopyDir(root, ZapDir);
            try { File.Delete(zip); } catch { }
            Fs.DeleteTree(tmp);
            cb(100, "Готово");
            string svc = Path.Combine(ZapDir, "service.bat");
            if (!File.Exists(svc))
                throw new Exception("Файлы не появились в " + ZapDir + ". Вероятно, их удалил антивирус (WinDivert). Добавьте папку в исключения и повторите установку.");
            Shortcut(svc, "zapret service", ZapDir);
            return "zapret " + tag + " установлен в " + ZapDir + ".\r\n" + hashMsg + "\r\nЯрлык создан на рабочем столе.\r\nАнтивирус может ругаться на WinDivert - это компонент zapret.";
        }

        public static string InstallTg(ProgressCb cb)
        {
            string tag;
            List<Asset> assets = GetAssets(TgRepo, out tag);
            string name;
            string arch = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE");
            if (string.Equals(arch, "ARM64", StringComparison.OrdinalIgnoreCase)) name = "TgWsProxy_windows_arm64.exe";
            else if (Environment.OSVersion.Version.Major < 10) name = Environment.Is64BitOperatingSystem ? "TgWsProxy_windows_7_64bit.exe" : "TgWsProxy_windows_7_32bit.exe";
            else name = "TgWsProxy_windows.exe";
            Asset a = assets.Find(delegate(Asset x) { return x.Name == name; });
            if (a == null) throw new Exception("В релизе нет файла " + name);
            foreach (Process p in Process.GetProcessesByName("TgWsProxy")) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
            Directory.CreateDirectory(TgDir);
            string dest = Path.Combine(TgDir, "TgWsProxy.exe");
            string hashMsg = Download(a, dest, 0, 100, cb);
            cb(100, "Готово");
            if (!File.Exists(dest))
                throw new Exception("Файл не появился в " + TgDir + ". Вероятно, его удалил антивирус. Добавьте папку в исключения и повторите установку.");
            Shortcut(dest, "TG WS Proxy", TgDir);
            return "TG WS Proxy " + tag + " установлен: " + dest + "\r\n" + hashMsg + "\r\nЯрлык создан на рабочем столе.";
        }

        public static string OpenZapret(ProgressCb cb)
        {
            string svc = Path.Combine(ZapDir, "service.bat");
            string msg = "zapret уже установлен, service.bat открыт.";
            if (!File.Exists(svc)) { msg = InstallZapret(cb) + "\r\nservice.bat открыт."; }
            ProcessStartInfo psi = new ProcessStartInfo(svc);
            psi.WorkingDirectory = ZapDir;
            psi.UseShellExecute = true;
            Process.Start(psi);
            return msg + "\r\nДальше: Run Tests -> подберите стратегию -> Install Service.";
        }

        public static string RunTg(ProgressCb cb)
        {
            string exe = Path.Combine(TgDir, "TgWsProxy.exe");
            string msg = "TG WS Proxy уже установлен, запущен.";
            if (!File.Exists(exe)) { msg = InstallTg(cb) + "\r\nTG WS Proxy запущен."; }
            ProcessStartInfo psi = new ProcessStartInfo(exe);
            psi.WorkingDirectory = TgDir;
            psi.UseShellExecute = true;
            Process.Start(psi);
            return msg + "\r\nЗначок в трее: выберите \"Open in Telegram\".";
        }
    }

    static class HwInfo
    {
        public class Item
        {
            public string Title;
            public List<string> Lines = new List<string>();
            public List<string> Urls = new List<string>();
            public string Short = "", Sub = "";
            public List<string> Det = new List<string>();
        }

        public static int RamModules = 0, RamSlots = 0;

        static string Brand(string m)
        {
            string u = (m ?? "").Trim().ToUpperInvariant();
            if (u.Length == 0 || u == "UNKNOWN" || u == "UNDEFINED" || u == "TO BE FILLED BY O.E.M." || u.StartsWith("0000")) return "";
            string[][] map = new string[][] {
                new string[] { "ASUS", "ASUS" }, new string[] { "MICRO-STAR", "MSI" }, new string[] { "MSI", "MSI" }, new string[] { "GIGABYTE", "Gigabyte" },
                new string[] { "ASROCK", "ASRock" }, new string[] { "BIOSTAR", "Biostar" }, new string[] { "DELL", "Dell" }, new string[] { "HEWLETT", "HP" },
                new string[] { "LENOVO", "Lenovo" }, new string[] { "ACER", "Acer" }, new string[] { "SAMSUNG", "Samsung" }, new string[] { "INTEL", "Intel" },
                new string[] { "NVIDIA", "NVIDIA" }, new string[] { "ADVANCED MICRO", "AMD" }, new string[] { "AMD", "AMD" }, new string[] { "EVGA", "EVGA" },
                new string[] { "ZOTAC", "Zotac" }, new string[] { "PALIT", "Palit" }, new string[] { "SAPPHIRE", "Sapphire" }, new string[] { "POWERCOLOR", "PowerColor" },
                new string[] { "KINGSTON", "Kingston" }, new string[] { "CRUCIAL", "Crucial" }, new string[] { "CORSAIR", "Corsair" }, new string[] { "G.SKILL", "G.Skill" },
                new string[] { "GSKILL", "G.Skill" }, new string[] { "HYNIX", "SK hynix" }, new string[] { "MICRON", "Micron" }, new string[] { "TOSHIBA", "Toshiba" },
                new string[] { "WESTERN", "WD" }, new string[] { "SEAGATE", "Seagate" }, new string[] { "PATRIOT", "Patriot" }, new string[] { "TEAM", "TeamGroup" },
                new string[] { "ADATA", "ADATA" }, new string[] { "XPG", "ADATA XPG" }, new string[] { "HIKVISION", "Hikvision" }, new string[] { "APACER", "Apacer" }
            };
            foreach (string[] kv in map) if (u.IndexOf(kv[0], StringComparison.Ordinal) >= 0) return kv[1];
            if (u == "HP" || u.StartsWith("HP ")) return "HP";
            string first = m.Trim().Split(new char[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries)[0];
            return first;
        }

        static string RamVendor(string m)
        {
            string t = (m ?? "").Trim().ToUpperInvariant();
            switch (t)
            {
                case "859B": return "Crucial";
                case "04CD": return "G.Skill";
                case "AD00": case "80AD": return "SK hynix";
                case "CE00": case "80CE": return "Samsung";
                case "9801": case "0198": return "Kingston";
                case "029E": return "Corsair";
                case "2C00": case "802C": return "Micron";
            }
            return Brand(m);
        }

        static string ShortCpu(string n)
        {
            string r = n ?? "";
            r = System.Text.RegularExpressions.Regex.Replace(r, @"\((R|TM|tm|r)\)", "");
            r = System.Text.RegularExpressions.Regex.Replace(r, @"\s*@.*$", "");
            r = System.Text.RegularExpressions.Regex.Replace(r, @"\s+with\s+.*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            r = System.Text.RegularExpressions.Regex.Replace(r, @"\b\d+-Core\b", "");
            r = System.Text.RegularExpressions.Regex.Replace(r, @"\b\d+(st|nd|rd|th) Gen\b", "");
            r = System.Text.RegularExpressions.Regex.Replace(r, @"\b(Processor|CPU)\b", "");
            r = System.Text.RegularExpressions.Regex.Replace(r, @"\s+", " ").Trim();
            return r;
        }

        static string CleanDisk(string m)
        {
            string r = (m ?? "").Replace(" SCSI Disk Device", "").Replace(" ATA Device", "").Replace("ATA ", "").Replace("NVMe ", "").Replace("WDC ", "WD ");
            return System.Text.RegularExpressions.Regex.Replace(r, @"\s+", " ").Trim();
        }

        static string GpuPartner(string pnp)
        {
            System.Text.RegularExpressions.Match mt = System.Text.RegularExpressions.Regex.Match(pnp ?? "", @"SUBSYS_[0-9A-Fa-f]{4}([0-9A-Fa-f]{4})");
            if (!mt.Success) return "";
            switch (mt.Groups[1].Value.ToUpperInvariant())
            {
                case "1458": return "Gigabyte";
                case "1043": return "ASUS";
                case "1462": return "MSI";
                case "3842": return "EVGA";
                case "19DA": return "Zotac";
                case "1569": return "Palit";
                case "10B0": return "Gainward";
                case "1B4C": return "KFA2";
                case "148C": return "PowerColor";
                case "1DA2": case "174B": return "Sapphire";
                case "1682": return "XFX";
                case "196E": return "PNY";
                case "107D": return "Leadtek";
                case "1849": return "ASRock";
                case "7377": return "Colorful";
                case "103C": return "HP";
                case "1028": return "Dell";
                case "17AA": return "Lenovo";
            }
            return "";
        }

        static bool Has(string text, params string[] keys)
        {
            foreach (string k in keys)
                if (text.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        static string GpuUrl(string t)
        {
            if (Has(t, "nvidia", "geforce", "quadro", "rtx", "gtx"))
            {
                if (Has(t, "geforce", "rtx", "gtx")) return "https://www.nvidia.com/en-us/geforce/drivers/";
                return "https://www.nvidia.com/Download/index.aspx";
            }
            if (Has(t, "radeon", "amd"))
            {
                Match m = Regex.Match(t, @"RX\s*(\d{3,4})\s*(XTX|XT|GRE)?", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    string num = m.Groups[1].Value;
                    string suf = m.Groups[2].Success ? "-" + m.Groups[2].Value.ToLowerInvariant() : "";
                    string series = num.Length == 4 ? num.Substring(0, 1) + "000" : num.Substring(0, 1) + "00";
                    return "https://www.amd.com/en/support/downloads/drivers.html/graphics/radeon-rx/radeon-rx-" + series + "-series/amd-radeon-rx-" + num + suf + ".html";
                }
                return "https://www.amd.com/en/support/download/drivers.html";
            }
            if (Has(t, "intel"))
            {
                if (Has(t, "arc", "iris xe", "core ultra"))
                    return "https://www.intel.com/content/www/us/en/download/785597/intel-arc-iris-xe-graphics-windows.html";
                return "https://www.intel.com/content/www/us/en/support/articles/000090440/graphics.html";
            }
            return null;
        }

        static string ChipsetUrl(string cpuText, string board)
        {
            if (Has(cpuText, "intel"))
                return "https://www.intel.com/content/www/us/en/download/19347/chipset-inf-utility.html";
            if (Has(cpuText, "amd", "ryzen"))
            {
                Match m = Regex.Match(board ?? "", @"\b([ABX])(\d)(\d{2})", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    string chip = (m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value).ToLowerInvariant();
                    string sock = (m.Groups[2].Value == "6" || m.Groups[2].Value == "8") && chip != "b650" + "x" ? "am5" : "am4";
                    return "https://www.amd.com/en/support/downloads/drivers.html/chipsets/" + sock + "/" + chip + ".html";
                }
                return "https://www.amd.com/en/support/download/drivers.html";
            }
            return null;
        }

        static string BoardUrl(string man, string prod, string ver, string cpuText)
        {
            prod = Regex.Replace(prod, @"\s*\(.*?\)", "").Trim();
            if (prod.Length == 0) return null;
            if (Has(man, "asus"))
                return "https://www.asus.com/supportonly/" + Uri.EscapeDataString(prod.ToLowerInvariant()) + "/helpdesk_download/";
            if (Has(man, "micro-star", "msi"))
                return "https://www.msi.com/Motherboard/" + Regex.Replace(prod, @"\s+", "-") + "/support";
            if (Has(man, "asrock"))
            {
                string vendor = Has(cpuText, "amd", "ryzen") ? "AMD" : "Intel";
                return "https://www.asrock.com/MB/" + vendor + "/" + Uri.EscapeDataString(prod) + "/index.asp#Download";
            }
            if (Has(man, "gigabyte"))
            {
                string slug = Regex.Replace(prod, @"\s+", "-");
                Match r = Regex.Match(ver ?? "", @"^(\d)\.(\d|x)$", RegexOptions.IgnoreCase);
                if (r.Success) slug += "-rev-" + r.Groups[1].Value + (r.Groups[2].Value.ToLowerInvariant() == "x" ? "x" : r.Groups[2].Value);
                return "https://www.gigabyte.com/Motherboard/" + slug + "/support#support-dl-driver";
            }
            return null;
        }

        static string S(ManagementBaseObject o, string name)
        {
            try { object v = o[name]; return v == null ? "" : Regex.Replace(Convert.ToString(v).Trim(), @"\s+", " "); }
            catch { return ""; }
        }

        static long L(ManagementBaseObject o, string name)
        {
            try { object v = o[name]; return v == null ? 0 : Convert.ToInt64(v); }
            catch { return 0; }
        }

        static ManagementObjectCollection Q(string cls)
        {
            return new ManagementObjectSearcher("SELECT * FROM " + cls).Get();
        }

        static string Bytes1024(long b)
        {
            double gb = b / 1073741824.0;
            if (gb >= 1) return string.Format("{0:0.#} ГБ", Math.Round(gb, 1));
            return string.Format("{0:0} МБ", b / 1048576.0);
        }

        static string Bytes1000(long b)
        {
            if (b >= 950000000000L) return string.Format("{0:0.##} ТБ", b / 1e12);
            return string.Format("{0:0} ГБ", b / 1e9);
        }

        public static long GpuMemory(string name, long adapterRam)
        {
            try
            {
                using (RegistryKey cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                {
                    if (cls != null)
                    {
                        foreach (string sub in cls.GetSubKeyNames())
                        {
                            if (sub.Length != 4) continue;
                            using (RegistryKey k = cls.OpenSubKey(sub))
                            {
                                if (k == null) continue;
                                string desc = Convert.ToString(k.GetValue("DriverDesc"));
                                if (!string.Equals(desc, name, StringComparison.OrdinalIgnoreCase)) continue;
                                object v = k.GetValue("HardwareInformation.qwMemorySize");
                                if (v == null) v = k.GetValue("HardwareInformation.MemorySize");
                                long r = 0;
                                if (v is long) r = (long)v;
                                else if (v is byte[])
                                {
                                    byte[] bb = (byte[])v;
                                    if (bb.Length >= 8) r = BitConverter.ToInt64(bb, 0);
                                    else if (bb.Length >= 4) r = BitConverter.ToUInt32(bb, 0);
                                }
                                else if (v is int) r = (uint)(int)v;
                                if (r > 0) return r;
                            }
                        }
                    }
                }
            }
            catch { }
            return adapterRam;
        }

        static string RamType(long t)
        {
            switch (t)
            {
                case 20: return "DDR";
                case 21: return "DDR2";
                case 24: return "DDR3";
                case 26: return "DDR4";
                case 34: return "DDR5";
                case 27: return "LPDDR";
                case 28: return "LPDDR2";
                case 29: return "LPDDR3";
                case 30: return "LPDDR4";
                case 35: return "LPDDR5";
                default: return "DDR (тип не определён)";
            }
        }

        static long NumOrNeg(ManagementBaseObject o, string name)
        {
            try
            {
                object v = o[name];
                if (v == null) return -1;
                return Convert.ToInt64(v);
            }
            catch { return -1; }
        }

        public static int DiskTempMax = -1000;

        static Item SmartItem()
        {
            int maxT = -1000;
            Item it = new Item();
            it.Title = Loc.T("Здоровье дисков (SMART)");
            try
            {
                using (ManagementObjectSearcher ms = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_PhysicalDisk"))
                {
                    foreach (ManagementObject o in ms.Get())
                    {
                        string name = S(o, "FriendlyName");
                        long health = NumOrNeg(o, "HealthStatus");
                        string st = health == 0 ? Loc.T("Исправен") : (health == 1 ? Loc.T("Предупреждение") : (health == 2 ? Loc.T("Неисправен") : Loc.T("Не определено")));
                        it.Lines.Add(name + " — " + st);
                        List<string> parts = new List<string>();
                        string hoursText = null;
                        try
                        {
                            foreach (ManagementObject rc in o.GetRelated("MSFT_StorageReliabilityCounter"))
                            {
                                long t = NumOrNeg(rc, "Temperature");
                                if (t > 0) { parts.Add(t + " °C"); if (t > maxT) maxT = (int)t; }
                                long h = NumOrNeg(rc, "PowerOnHours");
                                hoursText = h > 0 ? string.Format(Loc.T("наработка {0:N0} ч"), h) : null;
                                long re = NumOrNeg(rc, "ReadErrorsUncorrected");
                                long we = NumOrNeg(rc, "WriteErrorsUncorrected");
                                if (re >= 0 && we >= 0) parts.Add(string.Format(Loc.T("ошибки чтения {0}, записи {1}"), re, we));
                                break;
                            }
                        }
                        catch { }
                        if (hoursText != null) parts.Insert(0, hoursText);
                        else if (parts.Count > 0) parts.Insert(0, Loc.T("наработка: нет данных"));
                        it.Lines.Add("      " + (parts.Count > 0 ? string.Join(" · ", parts.ToArray()) : Loc.T("Подробные данные недоступны (контроллер не отдаёт SMART)")));
                    }
                }
            }
            catch { }
            try
            {
                using (ManagementObjectSearcher ms = new ManagementObjectSearcher(@"root\wmi", "SELECT PredictFailure FROM MSStorageDriver_FailurePredictStatus"))
                    foreach (ManagementObject o in ms.Get())
                        if (Convert.ToBoolean(o["PredictFailure"])) { it.Lines.Insert(0, Loc.T("Внимание: диск сообщает о скором отказе")); break; }
            }
            catch { }
            if (it.Lines.Count == 0) it.Lines.Add(Loc.T("Не удалось получить данные SMART"));
            DiskTempMax = maxT;
            return it;
        }

        public static List<Item> Collect()
        {
            List<Item> res = new List<Item>();

            Item cpu = new Item(); cpu.Title = "Процессор";
            try
            {
                foreach (ManagementObject o in Q("Win32_Processor"))
                    cpu.Lines.Add(string.Format("{0} ({1} ядер, {2} потоков)", S(o, "Name"), L(o, "NumberOfCores"), L(o, "NumberOfLogicalProcessors")));
            }
            catch { }
            try
            {
                foreach (ManagementObject o in Q("Win32_Processor"))
                {
                    string nm = S(o, "Name");
                    long cores = L(o, "NumberOfCores"), th = L(o, "NumberOfLogicalProcessors"), mhz = L(o, "MaxClockSpeed"), l2 = L(o, "L2CacheSize"), l3 = L(o, "L3CacheSize");
                    cpu.Short = ShortCpu(nm);
                    cpu.Sub = string.Format("{0} ядер / {1} потоков{2}", cores, th, mhz > 0 ? " · до " + (mhz / 1000.0).ToString("0.0#") + " ГГц" : "");
                    cpu.Det.Add("Модель: " + nm.Trim());
                    cpu.Det.Add("Ядра / потоки: " + cores + " / " + th);
                    if (mhz > 0) cpu.Det.Add("Макс. частота: " + mhz + " МГц");
                    if (l2 > 0) cpu.Det.Add("Кэш L2: " + (l2 >= 1024 ? (l2 / 1024.0).ToString("0.#") + " МБ" : l2 + " КБ"));
                    if (l3 > 0) cpu.Det.Add("Кэш L3: " + (l3 >= 1024 ? (l3 / 1024.0).ToString("0.#") + " МБ" : l3 + " КБ"));
                    string sock = S(o, "SocketDesignation");
                    if (sock.Length > 0) cpu.Det.Add("Сокет: " + sock);
                    try { object v = o["VirtualizationFirmwareEnabled"]; if (v != null) cpu.Det.Add("Виртуализация: " + ((bool)v ? "включена" : "выключена")); } catch { }
                    break;
                }
            }
            catch { }
            if (cpu.Lines.Count == 0) cpu.Lines.Add("Не удалось определить");
            res.Add(cpu);

            Item gpu = new Item(); gpu.Title = "Видеокарта";
            try
            {
                foreach (ManagementObject o in Q("Win32_VideoController"))
                {
                    string n = S(o, "Name");
                    if (n.Length == 0) continue;
                    long mem = GpuMemory(n, L(o, "AdapterRAM"));
                    gpu.Lines.Add(mem > 0 ? string.Format("{0} ({1} видеопамяти)", n, Bytes1024(mem)) : n);
                }
            }
            catch { }
            if (gpu.Lines.Count == 0) gpu.Lines.Add("Не удалось определить");
            try
            {
                ManagementObject best = null; long bestMem = -1; int adapters = 0;
                foreach (ManagementObject o in Q("Win32_VideoController"))
                {
                    string n0 = S(o, "Name");
                    if (n0.Length == 0 || Has(n0, "basic", "remote", "virtual", "parsec", "meta")) continue;
                    adapters++;
                    long m0 = GpuMemory(n0, L(o, "AdapterRAM"));
                    if (m0 > bestMem) { bestMem = m0; best = o; }
                }
                if (best != null)
                {
                    string n1 = S(best, "Name").Replace("(R)", "").Replace("(TM)", "").Trim();
                    string partner = GpuPartner(S(best, "PNPDeviceID"));
                    string chip = n1;
                    if (chip.StartsWith("NVIDIA ", StringComparison.OrdinalIgnoreCase)) chip = chip.Substring(7);
                    else if (chip.StartsWith("AMD ", StringComparison.OrdinalIgnoreCase)) chip = chip.Substring(4);
                    bool own = partner == "" || partner == "NVIDIA" || partner == "AMD" || partner == "Intel";
                    gpu.Short = own ? n1 : partner + " " + chip;
                    string ver = S(best, "DriverVersion");
                    gpu.Sub = (bestMem > 0 ? Bytes1024(bestMem) : "") + (ver.Length > 0 ? (bestMem > 0 ? " · " : "") + "драйвер " + ver : "");
                    gpu.Det.Add("Модель: " + n1);
                    if (!own) gpu.Det.Add("Производитель карты: " + partner);
                    if (bestMem > 0) gpu.Det.Add("Видеопамять: " + Bytes1024(bestMem));
                    if (ver.Length > 0)
                    {
                        string dd = "";
                        try { string raw = S(best, "DriverDate"); if (raw.Length > 0) dd = " (" + ManagementDateTimeConverter.ToDateTime(raw).ToString("dd.MM.yyyy") + ")"; } catch { }
                        gpu.Det.Add("Драйвер: " + ver + dd);
                    }
                    long rw = L(best, "CurrentHorizontalResolution"), rh = L(best, "CurrentVerticalResolution"), hz = L(best, "CurrentRefreshRate");
                    if (rw > 0 && rh > 0) gpu.Det.Add("Разрешение: " + rw + "×" + rh + (hz > 0 ? " @ " + hz + " Гц" : ""));
                    if (adapters > 1) gpu.Det.Add("Видеокарт в системе: " + adapters);
                }
            }
            catch { }
            foreach (string ln in gpu.Lines) gpu.Urls.Add(GpuUrl(ln));
            res.Add(gpu);

            Item ram = new Item(); ram.Title = "Оперативная память";
            try
            {
                long total = 0; int count = 0; long type = 0, speed = 0;
                foreach (ManagementObject o in Q("Win32_PhysicalMemory"))
                {
                    total += L(o, "Capacity"); count++;
                    long t = L(o, "SMBIOSMemoryType");
                    if (t == 0) t = L(o, "MemoryType");
                    if (t != 0) type = t;
                    long sp = L(o, "ConfiguredClockSpeed");
                    if (sp == 0) sp = L(o, "Speed");
                    if (sp != 0) speed = sp;
                }
                if (count > 0)
                {
                    ram.Lines.Add(string.Format("{0}, {1}", RamType(type), Bytes1024(total)));
                    ram.Lines.Add(string.Format("Модулей: {0}{1}", count, speed > 0 ? ", частота " + speed + " МГц" : ""));
                }
            }
            catch { }
            try
            {
                int cnt = 0; long tot = 0, speed = 0, ttype = 0; string vend = "";
                List<string> mods = new List<string>();
                foreach (ManagementObject o in Q("Win32_PhysicalMemory"))
                {
                    cnt++;
                    long cap = L(o, "Capacity"); tot += cap;
                    string manu = RamVendor(S(o, "Manufacturer"));
                    string pn = S(o, "PartNumber").Trim();
                    string loc = S(o, "DeviceLocator").Trim();
                    long t0 = L(o, "SMBIOSMemoryType"); if (t0 == 0) t0 = L(o, "MemoryType"); if (t0 != 0) ttype = t0;
                    long sp0 = L(o, "ConfiguredClockSpeed"); if (sp0 == 0) sp0 = L(o, "Speed"); if (sp0 != 0) speed = sp0;
                    if (vend.Length == 0 && manu.Length > 0) vend = manu;
                    mods.Add((loc.Length > 0 ? loc : "Модуль " + cnt) + ": " + Bytes1024(cap) + (manu.Length > 0 ? ", " + manu : "") + (pn.Length > 0 ? ", " + pn : ""));
                }
                int slots = 0; long mx = 0;
                try
                {
                    foreach (ManagementObject o in Q("Win32_PhysicalMemoryArray"))
                    {
                        slots += (int)L(o, "MemoryDevices");
                        long m1 = L(o, "MaxCapacity");
                        if (m1 <= 0 || m1 == 2147483648L) m1 = L(o, "MaxCapacityEx");
                        mx += m1;
                    }
                }
                catch { }
                RamModules = cnt; RamSlots = slots;
                if (cnt > 0)
                {
                    ram.Short = (vend.Length > 0 ? vend + " " : "") + RamType(ttype) + " " + Bytes1024(tot);
                    ram.Sub = string.Format("Занято слотов: {0}{1}{2}", cnt, slots > 0 ? " из " + slots : "", speed > 0 ? " · " + speed + " МГц" : "");
                    ram.Det.Add("Объём: " + Bytes1024(tot));
                    ram.Det.Add("Тип: " + RamType(ttype));
                    if (speed > 0) ram.Det.Add("Частота: " + speed + " МГц");
                    ram.Det.Add("Занято слотов: " + cnt + (slots > 0 ? " из " + slots : ""));
                    if (mx > 0) ram.Det.Add("Максимум платы: " + Bytes1024(mx * 1024));
                    ram.Det.AddRange(mods);
                }
            }
            catch { }
            if (ram.Lines.Count == 0) ram.Lines.Add("Не удалось определить");
            res.Add(ram);

            Item disks = new Item(); disks.Title = "Накопители";
            try
            {
                Dictionary<string, string> kinds = new Dictionary<string, string>();
                try
                {
                    using (ManagementObjectSearcher ms = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_PhysicalDisk"))
                    {
                        foreach (ManagementObject o in ms.Get())
                        {
                            long media = L(o, "MediaType");
                            long bus = L(o, "BusType");
                            string k = media == 4 ? "SSD" : (media == 3 ? "HDD" : "");
                            if (bus == 17) k = k.Length > 0 ? "NVMe " + k : "NVMe";
                            kinds[S(o, "FriendlyName")] = k;
                        }
                    }
                }
                catch { }
                foreach (ManagementObject o in Q("Win32_DiskDrive"))
                {
                    string model = S(o, "Model");
                    long size = L(o, "Size");
                    string kind;
                    kinds.TryGetValue(model, out kind);
                    if (string.IsNullOrEmpty(kind) && S(o, "InterfaceType") == "USB") kind = "USB";
                    disks.Lines.Add(string.Format("{0}: {1}{2}", model, Bytes1000(size), string.IsNullOrEmpty(kind) ? "" : " (" + kind + ")"));
                }
            }
            catch { }
            try
            {
                int dn = 0;
                foreach (ManagementObject o in Q("Win32_DiskDrive"))
                {
                    if (dn == 0) { disks.Short = CleanDisk(S(o, "Model")); disks.Sub = Bytes1000(L(o, "Size")); }
                    dn++;
                }
                if (dn > 1) disks.Sub += " · всего накопителей: " + dn;
            }
            catch { }
            if (disks.Lines.Count == 0) disks.Lines.Add("Не удалось определить");
            res.Add(disks);
            res.Add(SmartItem());

            Item mb = new Item(); mb.Title = "Материнская плата";
            try
            {
                string cpuText = cpu.Lines.Count > 0 ? cpu.Lines[0] : "";
                string boardProd = "";
                foreach (ManagementObject o in Q("Win32_BaseBoard"))
                {
                    mb.Lines.Add((S(o, "Manufacturer") + " " + S(o, "Product")).Trim());
                    mb.Urls.Add(BoardUrl(S(o, "Manufacturer"), S(o, "Product"), S(o, "Version"), cpuText));
                    boardProd = S(o, "Product");
                    string mf = S(o, "Manufacturer");
                    mb.Short = (Brand(mf) + " " + boardProd).Trim();
                    mb.Det.Add("Производитель: " + mf.Trim());
                    mb.Det.Add("Модель: " + boardProd.Trim());
                    string bv = S(o, "Version");
                    if (bv.Length > 0 && !Has(bv, "default", "o.e.m", "not applicable")) mb.Det.Add("Версия платы: " + bv.Trim());
                }
                foreach (ManagementObject o in Q("Win32_BIOS"))
                {
                    string ver = S(o, "SMBIOSBIOSVersion"), bvd = S(o, "Manufacturer"), dt = "";
                    try { string raw = S(o, "ReleaseDate"); if (raw.Length > 0) dt = ManagementDateTimeConverter.ToDateTime(raw).ToString("dd.MM.yyyy"); } catch { }
                    mb.Sub = "BIOS " + ver + (dt.Length > 0 ? " · " + dt : "");
                    mb.Det.Add("BIOS: " + (bvd.Length > 0 ? bvd + " " : "") + ver + (dt.Length > 0 ? " (" + dt + ")" : ""));
                    break;
                }
            }
            catch { }
            if (mb.Lines.Count == 0) mb.Lines.Add("Не удалось определить");
            string bp = mb.Lines.Count > 0 ? mb.Lines[0] : "";
            foreach (string ln in cpu.Lines) cpu.Urls.Add(ChipsetUrl(ln, bp));
            res.Add(mb);

            return res;
        }
    }

    class StartupItem
    {
        public string Name, Command, ExePath, SourceText, Desc, ValueName, ApprovedSub, ImpactNote, ShortName, Info;
        public bool Hklm, Enabled;
        public int Impact;
        public ToggleSwitch Sw;
        public Label StateLabel;
    }

    static class StartupManager
    {
        const string RunSub = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string Run32Sub = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
        const string ApprBase = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

        static RegistryKey Root(bool hklm)
        {
            return RegistryKey.OpenBaseKey(hklm ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, RegistryView.Registry64);
        }

        static bool IsEnabled(bool hklm, string appr, string name)
        {
            try
            {
                using (RegistryKey r = Root(hklm))
                using (RegistryKey k = r.OpenSubKey(ApprBase + appr))
                {
                    if (k == null) return true;
                    byte[] b = k.GetValue(name) as byte[];
                    if (b == null || b.Length == 0) return true;
                    return (b[0] & 1) == 0;
                }
            }
            catch { return true; }
        }

        public static void SetEnabled(StartupItem it, bool on)
        {
            using (RegistryKey r = Root(it.Hklm))
            using (RegistryKey k = r.CreateSubKey(ApprBase + it.ApprovedSub))
            {
                byte[] b = new byte[12];
                if (on) b[0] = 2;
                else
                {
                    b[0] = 3;
                    BitConverter.GetBytes(DateTime.Now.ToFileTime()).CopyTo(b, 4);
                }
                k.SetValue(it.ValueName, b, RegistryValueKind.Binary);
            }
            it.Enabled = on;
        }

        static string ParseExe(string cmd)
        {
            string c = Environment.ExpandEnvironmentVariables((cmd ?? "").Trim());
            if (c.StartsWith("\""))
            {
                int e = c.IndexOf('"', 1);
                if (e > 1) return c.Substring(1, e - 1);
            }
            int ix = c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (ix > 0) return c.Substring(0, ix + 4).Trim('"');
            return c;
        }

        static string ResolveLnk(string file)
        {
            if (!file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return file;
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                object sh = Activator.CreateInstance(t);
                object lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { file });
                string tgt = (string)lnk.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, lnk, null);
                return string.IsNullOrEmpty(tgt) ? file : tgt;
            }
            catch { return file; }
        }

        static readonly string[][] Known = new string[][] {
            new string[] { "onedrive", "OneDrive", "Облачное хранилище Microsoft, синхронизирует файлы" },
            new string[] { "teams", "Microsoft Teams", "Мессенджер и видеозвонки для работы" },
            new string[] { "steam", "Steam", "Магазин и библиотека игр" },
            new string[] { "epic", "Epic Games", "Магазин и лаунчер игр Epic" },
            new string[] { "discord", "Discord", "Голосовой и текстовый чат для игроков" },
            new string[] { "spotify", "Spotify", "Музыкальный сервис" },
            new string[] { "telegram", "Telegram", "Мессенджер" },
            new string[] { "skype", "Skype", "Видеозвонки и сообщения" },
            new string[] { "zoom", "Zoom", "Видеоконференции" },
            new string[] { "creative cloud", "Adobe Creative Cloud", "Менеджер приложений Adobe" },
            new string[] { "adobe", "Adobe", "Фоновые службы программ Adobe" },
            new string[] { "nvbackend", "NVIDIA Experience", "Драйверы и оптимизация игр NVIDIA" },
            new string[] { "nvidia", "NVIDIA", "Служба драйверов видеокарты NVIDIA" },
            new string[] { "rthd", "Realtek Audio", "Диспетчер звука Realtek" },
            new string[] { "realtek", "Realtek", "Драйвер звука или сети Realtek" },
            new string[] { "securityhealth", "Безопасность Windows", "Значок защиты Windows в трее" },
            new string[] { "msedge", "Microsoft Edge", "Быстрый запуск браузера Edge" },
            new string[] { "googleupdate", "Google Update", "Автообновление программ Google" },
            new string[] { "googledrive", "Google Диск", "Облачное хранилище Google" },
            new string[] { "chrome", "Google Chrome", "Браузер Chrome" },
            new string[] { "yandex", "Яндекс", "Браузер и сервисы Яндекса" },
            new string[] { "razer", "Razer Synapse", "Настройка устройств Razer" },
            new string[] { "icue", "Corsair iCUE", "Управление подсветкой и устройствами Corsair" },
            new string[] { "armoury", "Armoury Crate", "Управление устройствами ASUS и ROG" },
            new string[] { "itunes", "iTunes", "Медиаплеер Apple" },
            new string[] { "dropbox", "Dropbox", "Облачное хранилище" },
            new string[] { "qbittorrent", "qBittorrent", "Торрент-клиент" },
            new string[] { "utorrent", "uTorrent", "Торрент-клиент" },
            new string[] { "afterburner", "MSI Afterburner", "Мониторинг и разгон видеокарты" },
            new string[] { "logitech", "Logitech", "Настройка мыши и клавиатуры Logitech" },
            new string[] { "wallpaper", "Wallpaper Engine", "Живые обои для рабочего стола" },
            new string[] { "jusched", "Java Update", "Автообновление Java" },
            new string[] { "kaspersky", "Kaspersky", "Антивирус" },
            new string[] { "avast", "Avast", "Антивирус" },
            new string[] { "zapret", "zapret", "Обход блокировок сайтов" }
        };

        static string Shorten(string t, int max)
        {
            t = (t ?? "").Replace("(R)", "").Replace("(TM)", "").Replace("®", "").Replace("™", "");
            t = Regex.Replace(t, @"\s+(Corporation|Corp\.?|Inc\.?|Ltd\.?|Co\.?,? Ltd\.?)$", "", RegexOptions.IgnoreCase).Trim();
            if (t.Length <= max) return t;
            int cut = t.LastIndexOf(' ', max - 1);
            if (cut < max / 2) cut = max - 1;
            return t.Substring(0, cut).TrimEnd(' ', ',', '-', '.') + "…";
        }

        static void Fill(StartupItem it)
        {
            string desc = "", prod = "", comp = "";
            bool exists = false;
            try
            {
                if (!string.IsNullOrEmpty(it.ExePath) && File.Exists(it.ExePath))
                {
                    exists = true;
                    FileVersionInfo vi = FileVersionInfo.GetVersionInfo(it.ExePath);
                    desc = (vi.FileDescription ?? "").Trim();
                    prod = (vi.ProductName ?? "").Trim();
                    comp = (vi.CompanyName ?? "").Trim();
                }
            }
            catch { }
            string key = (it.Name + " " + it.ExePath + " " + prod).ToLowerInvariant();
            foreach (string[] k in Known)
            {
                if (key.IndexOf(k[0], StringComparison.Ordinal) >= 0)
                {
                    it.ShortName = k[1]; it.Info = k[2];
                    it.Desc = it.SourceText;
                    return;
                }
            }
            string nm = prod.Length > 0 ? prod : (desc.Length > 0 ? desc : it.Name);
            it.ShortName = Shorten(nm, 26);
            if (!exists) it.Info = "Файл программы не найден, запись можно отключить";
            else if (desc.Length > 0 && !string.Equals(desc, nm, StringComparison.OrdinalIgnoreCase)) it.Info = Shorten(desc, 60);
            else if (comp.Length > 0) it.Info = "Программа от " + Shorten(comp, 40);
            else it.Info = "Фоновая программа, запускается вместе с Windows";
            it.Desc = it.SourceText;
        }

        static void AddRun(List<StartupItem> l, bool hklm, string path, string appr, string src)
        {
            try
            {
                using (RegistryKey r = Root(hklm))
                using (RegistryKey k = r.OpenSubKey(path))
                {
                    if (k == null) return;
                    foreach (string name in k.GetValueNames())
                    {
                        if (name.Length == 0) continue;
                        string cmd = k.GetValue(name) as string;
                        if (cmd == null) continue;
                        StartupItem it = new StartupItem();
                        it.Name = name; it.ValueName = name; it.Command = cmd;
                        it.ExePath = ParseExe(cmd); it.SourceText = src;
                        it.Hklm = hklm; it.ApprovedSub = appr;
                        it.Enabled = IsEnabled(hklm, appr, name);
                        l.Add(it);
                    }
                }
            }
            catch { }
        }

        static void AddFolder(List<StartupItem> l, bool hklm, string dir, string src)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                foreach (string f in Directory.GetFiles(dir))
                {
                    string fn = Path.GetFileName(f);
                    if (fn.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                    StartupItem it = new StartupItem();
                    it.Name = Path.GetFileNameWithoutExtension(fn); it.ValueName = fn; it.Command = f;
                    it.ExePath = ResolveLnk(f); it.SourceText = src;
                    it.Hklm = hklm; it.ApprovedSub = "StartupFolder";
                    it.Enabled = IsEnabled(hklm, "StartupFolder", fn);
                    l.Add(it);
                }
            }
            catch { }
        }

        static bool Any(string t, params string[] keys)
        {
            foreach (string k in keys)
                if (t.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        static void Estimate(StartupItem it)
        {
            string key = (it.Name + " " + it.ExePath);
            try
            {
                string pn = Path.GetFileNameWithoutExtension(it.ExePath);
                if (!string.IsNullOrEmpty(pn))
                {
                    double cpu = 0; double mb = 0; bool found = false;
                    foreach (Process p in Process.GetProcessesByName(pn))
                    {
                        found = true;
                        try { cpu += p.TotalProcessorTime.TotalSeconds; } catch { }
                        try { mb += p.WorkingSet64 / 1048576.0; } catch { }
                        p.Dispose();
                    }
                    if (found)
                    {
                        it.Impact = (cpu >= 20 || mb >= 400) ? 2 : ((cpu >= 5 || mb >= 120) ? 1 : 0);
                        it.ImpactNote = string.Format("ЦП {0:0} с, ОЗУ {1:0} МБ", cpu, mb);
                        return;
                    }
                }
            }
            catch { }
            if (Any(key, "teams", "steam", "epic", "adobe", "creative cloud", "battle.net", "ubisoft", "uplay", "ea desktop", "origin", "skype"))
            { it.Impact = 2; it.ImpactNote = "по типу программы"; return; }
            if (Any(key, "discord", "spotify", "onedrive", "zoom", "dropbox", "nvidia", "razer", "icue", "armoury", "itunes", "googledrive", "yandex", "mail.ru", "update"))
            { it.Impact = 1; it.ImpactNote = "по типу программы"; return; }
            long size = 0;
            try { if (File.Exists(it.ExePath)) size = new FileInfo(it.ExePath).Length; } catch { }
            it.Impact = size > 80L * 1048576 ? 1 : 0;
            it.ImpactNote = size > 0 ? string.Format("по размеру файла {0:0.#} МБ", size / 1048576.0) : "по типу программы";
        }

        public static List<StartupItem> Collect()
        {
            List<StartupItem> l = new List<StartupItem>();
            AddRun(l, false, RunSub, "Run", "Реестр, текущий пользователь");
            AddRun(l, true, RunSub, "Run", "Реестр, все пользователи");
            AddRun(l, true, Run32Sub, "Run32", "Реестр, все пользователи, 32-бит");
            AddFolder(l, false, Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Папка автозагрузки");
            AddFolder(l, true, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "Папка автозагрузки, все пользователи");
            foreach (StartupItem it in l) { Fill(it); Estimate(it); }
            l.Sort(delegate(StartupItem a, StartupItem b) {
                int c = b.Impact.CompareTo(a.Impact);
                return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            });
            return l;
        }
    }

    static class OptTweaks
    {
        const string Gfx = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
        const string SysProf = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
        const string GamesKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games";
        const string GameBar = @"Software\Microsoft\GameBar";
        const string GameDvr = @"Software\Microsoft\Windows\CurrentVersion\GameDVR";
        const string GameCfg = @"System\GameConfigStore";
        const string Mouse = @"Control Panel\Mouse";
        const string Pers = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        const string WinMetrics = @"Control Panel\Desktop\WindowMetrics";
        const string Adv = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        const string BgApps = @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications";
        const string Balanced = "381b4222-f694-41f0-9685-ff5bb260df2e";
        const string HighPerf = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";

        static RegistryKey Root(bool hklm)
        {
            return RegistryKey.OpenBaseKey(hklm ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, RegistryView.Registry64);
        }

        static object Get(bool hklm, string path, string name)
        {
            try
            {
                using (RegistryKey r = Root(hklm))
                using (RegistryKey k = r.OpenSubKey(path))
                {
                    return k == null ? null : k.GetValue(name);
                }
            }
            catch { return null; }
        }

        static void Set(bool hklm, string path, string name, object v, RegistryValueKind kind)
        {
            using (RegistryKey r = Root(hklm))
            using (RegistryKey k = r.CreateSubKey(path))
                k.SetValue(name, v, kind);
        }

        static void D(bool hklm, string path, string name, int v) { Set(hklm, path, name, v, RegistryValueKind.DWord); }
        static void Str(bool hklm, string path, string name, string v) { Set(hklm, path, name, v, RegistryValueKind.String); }
        static bool IsInt(object o, int v) { return o is int && (int)o == v; }
        static bool IsStr(object o, string v) { return o is string && (string)o == v; }

        static int lastExit;

        static string Powercfg(string args)
        {
            ProcessStartInfo psi = new ProcessStartInfo("powercfg.exe", args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            try { psi.StandardOutputEncoding = System.Text.Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage); }
            catch { }
            using (Process p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                lastExit = p.ExitCode;
                return o;
            }
        }

        static void SetPlan(string guid)
        {
            Powercfg("/setactive " + guid);
            if (lastExit == 0) return;
            string o = Powercfg("-duplicatescheme " + guid);
            Match m = Regex.Match(o, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
            if (!m.Success) throw new Exception("Не удалось создать схему питания.");
            Powercfg("/setactive " + m.Value);
            if (lastExit != 0) throw new Exception("Не удалось включить схему питания.");
        }

        static Tweak T(string title, string desc, Func<bool> isOn, Action on, Action off)
        {
            Tweak t = new Tweak();
            t.Title = title; t.Desc = desc; t.IsOn = isOn; t.On = on; t.Off = off;
            return t;
        }

        public static List<Tweak> Build()
        {
            List<Tweak> l = new List<Tweak>();

            l.Add(T("Игровой режим Windows", "Выделяет больше ресурсов игре и ограничивает фоновые задачи",
                delegate { object v = Get(false, GameBar, "AutoGameModeEnabled"); return v == null || IsInt(v, 1); },
                delegate { D(false, GameBar, "AutoGameModeEnabled", 1); },
                delegate { D(false, GameBar, "AutoGameModeEnabled", 0); }));

            l.Add(T("Схема питания «Высокая производительность»", "Процессор не снижает частоту для экономии энергии",
                delegate {
                    string o = Powercfg("/getactivescheme");
                    return Regex.IsMatch(o, "8c5e7fda|e9a42b02|High performance|Ultimate|Высокая производительность|Максимальная производительность", RegexOptions.IgnoreCase); },
                delegate { SetPlan(HighPerf); },
                delegate { SetPlan(Balanced); }));

            l.Add(T("Аппаратное планирование GPU", "Видеокарта сама управляет памятью, снижая нагрузку на процессор. Нужна перезагрузка",
                delegate { return IsInt(Get(true, Gfx, "HwSchMode"), 2); },
                delegate { D(true, Gfx, "HwSchMode", 2); },
                delegate { D(true, Gfx, "HwSchMode", 1); }));

            l.Add(T("Отключить запись игр (Xbox Game DVR)", "Убирает фоновую запись видео и клипов, которая нагружает систему",
                delegate { return IsInt(Get(false, GameDvr, "AppCaptureEnabled"), 0); },
                delegate { D(false, GameDvr, "AppCaptureEnabled", 0); D(false, GameCfg, "GameDVR_Enabled", 0); },
                delegate { D(false, GameDvr, "AppCaptureEnabled", 1); D(false, GameCfg, "GameDVR_Enabled", 1); }));

            l.Add(T("Приоритет игр в планировщике", "Игры получают больше времени процессора и видеокарты. Прирост небольшой",
                delegate { return IsInt(Get(true, SysProf, "SystemResponsiveness"), 10) && IsStr(Get(true, GamesKey, "Scheduling Category"), "High"); },
                delegate {
                    D(true, SysProf, "SystemResponsiveness", 10);
                    D(true, GamesKey, "GPU Priority", 8); D(true, GamesKey, "Priority", 6);
                    Str(true, GamesKey, "Scheduling Category", "High"); },
                delegate {
                    D(true, SysProf, "SystemResponsiveness", 20);
                    D(true, GamesKey, "GPU Priority", 8); D(true, GamesKey, "Priority", 2);
                    Str(true, GamesKey, "Scheduling Category", "Medium"); }));

            l.Add(T("Снять ограничение сетевого трафика", "Отключает троттлинг сети в мультимедийном планировщике, помогает снизить задержки",
                delegate { return IsInt(Get(true, SysProf, "NetworkThrottlingIndex"), -1); },
                delegate { D(true, SysProf, "NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF)); },
                delegate { D(true, SysProf, "NetworkThrottlingIndex", 10); }));

            l.Add(T("Отключить ускорение мыши", "Курсор двигается линейно, удобно для шутеров. Вступает в силу после входа в систему",
                delegate { return IsStr(Get(false, Mouse, "MouseSpeed"), "0"); },
                delegate { Str(false, Mouse, "MouseSpeed", "0"); Str(false, Mouse, "MouseThreshold1", "0"); Str(false, Mouse, "MouseThreshold2", "0"); },
                delegate { Str(false, Mouse, "MouseSpeed", "1"); Str(false, Mouse, "MouseThreshold1", "6"); Str(false, Mouse, "MouseThreshold2", "10"); }));

            l.Add(T("Отключить прозрачность Windows", "Убирает эффекты размытия, немного разгружает видеокарту",
                delegate { return IsInt(Get(false, Pers, "EnableTransparency"), 0); },
                delegate { D(false, Pers, "EnableTransparency", 0); },
                delegate { D(false, Pers, "EnableTransparency", 1); }));

            l.Add(T("Отключить анимации окон", "Окна и панель задач открываются без плавных переходов",
                delegate { return IsStr(Get(false, WinMetrics, "MinAnimate"), "0"); },
                delegate { Str(false, WinMetrics, "MinAnimate", "0"); D(false, Adv, "TaskbarAnimations", 0); },
                delegate { Str(false, WinMetrics, "MinAnimate", "1"); D(false, Adv, "TaskbarAnimations", 1); }));

            l.Add(T("Запретить фоновую работу приложений", "Магазинные приложения не работают в фоне и не расходуют ресурсы",
                delegate { return IsInt(Get(false, BgApps, "GlobalUserDisabled"), 1); },
                delegate { D(false, BgApps, "GlobalUserDisabled", 1); },
                delegate { D(false, BgApps, "GlobalUserDisabled", 0); }));

            return l;
        }
    }

    static class SysInfo
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetComputerNameEx(int nameType, string name);

        static string Reg(string name)
        {
            try
            {
                using (RegistryKey bk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey k = bk.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    if (k == null) return "";
                    object v = k.GetValue(name);
                    return v == null ? "" : Convert.ToString(v);
                }
            }
            catch { return ""; }
        }

        static string License()
        {
            try
            {
                using (ManagementObjectSearcher ms = new ManagementObjectSearcher(
                    "SELECT LicenseStatus FROM SoftwareLicensingProduct WHERE ApplicationId='55c92734-d682-4d71-983e-d6ec3f16059f' AND PartialProductKey IS NOT NULL"))
                {
                    foreach (ManagementObject o in ms.Get())
                    {
                        int st = Convert.ToInt32(o["LicenseStatus"]);
                        switch (st)
                        {
                            case 1: return "Да, Windows активирована";
                            case 0: return "Нет, Windows не активирована";
                            case 2: return "Нет, льготный период первоначальной установки";
                            case 3: return "Нет, льготный период (временная лицензия)";
                            case 4: return "Нет, лицензия не прошла проверку подлинности";
                            case 5: return "Нет, требуется активация";
                            case 6: return "Да, расширенный льготный период";
                            default: return "Статус лицензии: " + st;
                        }
                    }
                }
            }
            catch { }
            return "Не удалось определить";
        }

        public static string[] Collect()
        {
            string edition = "";
            try
            {
                using (ManagementObjectSearcher ms = new ManagementObjectSearcher("SELECT Caption FROM Win32_OperatingSystem"))
                    foreach (ManagementObject o in ms.Get()) edition = Convert.ToString(o["Caption"]).Trim();
            }
            catch { }
            edition = Regex.Replace(edition, @"^(Microsoft|Майкрософт)\s+", "", RegexOptions.IgnoreCase);
            if (edition.Length == 0) edition = Reg("ProductName");

            string ver = Reg("DisplayVersion");
            if (ver.Length == 0) ver = Reg("ReleaseId");
            string build = Reg("CurrentBuild");
            string ubr = Reg("UBR");
            string verText = ver;
            if (build.Length > 0) verText += (verText.Length > 0 ? " " : "") + "(сборка " + build + (ubr.Length > 0 ? "." + ubr : "") + ")";
            if (verText.Length == 0) verText = "Не удалось определить";

            string arch = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432");
            if (string.IsNullOrEmpty(arch)) arch = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE");
            string cpu = "AMD64".Equals(arch, StringComparison.OrdinalIgnoreCase) ? "x64"
                : ("ARM64".Equals(arch, StringComparison.OrdinalIgnoreCase) ? "ARM64" : "x86");
            string type = (Environment.Is64BitOperatingSystem ? "64-разрядная" : "32-разрядная") + " операционная система, процессор " + cpu;

            return new string[] { edition, verText, License(), type, Environment.MachineName };
        }

        public static string Validate(string name)
        {
            if (name.Length < 1 || name.Length > 15) return "Имя должно содержать от 1 до 15 символов.";
            if (!Regex.IsMatch(name, @"^[A-Za-z0-9\-]+$")) return "Допустимы только латинские буквы, цифры и дефис.";
            if (name.StartsWith("-") || name.EndsWith("-")) return "Имя не должно начинаться или заканчиваться дефисом.";
            if (Regex.IsMatch(name, @"^\d+$")) return "Имя не может состоять только из цифр.";
            return null;
        }

        public static void Rename(string name)
        {
            if (!SetComputerNameEx(5, name))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    class Tweak
    {
        public string Title;
        public string Desc;
        public Func<bool> IsOn;
        public Action On;
        public Action Off;
        public ToggleSwitch Sw;
        public Label StateLabel;
    }

    static class ExplorerTweaks
    {
        const string Adv = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        const string Exp = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
        const string Cls = @"Software\Classes\CLSID\";
        const string Pinned = "System.IsPinnedToNameSpaceTree";
        const string Home = "{f874310e-b6b7-47dc-bc84-b9e6b38f5903}";
        const string Gallery = "{e88865ea-0e1c-4e20-9aa6-edcd0212c87c}";
        const string Network = "{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}";
        const string Recycle = "{645FF040-5081-101B-9F08-00AA002F954E}";
        const string ClassicMenu = "{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";
        const string HideIcons = @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";
        const string HideIconsClassic = @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\ClassicStartMenu";

        [DllImport("shell32.dll")]
        static extern void SHChangeNotify(int evt, uint flags, IntPtr a, IntPtr b);

        public static void Notify()
        {
            try { SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); } catch { }
        }

        static int? Get(string path, string name)
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(path))
            {
                if (k == null) return null;
                object v = k.GetValue(name);
                if (v is int) return (int)v;
                return null;
            }
        }

        static void Set(string path, string name, int v)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(path))
                k.SetValue(name, v, RegistryValueKind.DWord);
        }

        static void Del(string path, string name)
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(path, true))
            {
                if (k != null) k.DeleteValue(name, false);
            }
        }

        static Tweak Hide(string title, string desc, string clsid)
        {
            Tweak t = new Tweak();
            t.Title = title; t.Desc = desc;
            t.IsOn = delegate { int? v = Get(Cls + clsid, Pinned); return v.HasValue && v.Value == 0; };
            t.On = delegate { Set(Cls + clsid, Pinned, 0); };
            t.Off = delegate { Del(Cls + clsid, Pinned); };
            return t;
        }

        public static List<Tweak> Build()
        {
            List<Tweak> l = new List<Tweak>();

            Tweak a = new Tweak();
            a.Title = "Открывать Проводник в «Этот компьютер»";
            a.Desc = "Вместо раздела «Главная» при запуске откроются диски и папки";
            a.IsOn = delegate { int? v = Get(Adv, "LaunchTo"); return v.HasValue && v.Value == 1; };
            a.On = delegate { Set(Adv, "LaunchTo", 1); };
            a.Off = delegate { Del(Adv, "LaunchTo"); };
            l.Add(a);

            l.Add(Hide("Скрыть кнопку «Главная»", "Убирает пункт «Главная» из панели навигации", Home));
            l.Add(Hide("Скрыть кнопку «Галерея»", "Убирает пункт «Галерея» из панели навигации", Gallery));
            l.Add(Hide("Скрыть кнопку «Сеть»", "Убирает пункт «Сеть» из панели навигации", Network));

            Tweak r = new Tweak();
            r.Title = "Показывать «Корзину» в панели навигации";
            r.Desc = "Добавляет корзину в левую панель Проводника";
            r.IsOn = delegate { int? v = Get(Cls + Recycle, Pinned); return v.HasValue && v.Value == 1; };
            r.On = delegate { Set(Cls + Recycle, Pinned, 1); };
            r.Off = delegate { Del(Cls + Recycle, Pinned); };
            l.Add(r);

            Tweak d = new Tweak();
            d.Title = "Скрыть значок «Корзина» на рабочем столе";
            d.Desc = "Рабочий стол остаётся без значка корзины";
            d.IsOn = delegate { int? v = Get(HideIcons, Recycle); return v.HasValue && v.Value == 1; };
            d.On = delegate { Set(HideIcons, Recycle, 1); Set(HideIconsClassic, Recycle, 1); };
            d.Off = delegate { Set(HideIcons, Recycle, 0); Set(HideIconsClassic, Recycle, 0); };
            l.Add(d);

            Tweak c = new Tweak();
            c.Title = "Компактный вид";
            c.Desc = "Уменьшает отступы между элементами в списках Проводника";
            c.IsOn = delegate { int? v = Get(Adv, "UseCompactMode"); return v.HasValue && v.Value == 1; };
            c.On = delegate { Set(Adv, "UseCompactMode", 1); };
            c.Off = delegate { Set(Adv, "UseCompactMode", 0); };
            l.Add(c);

            Tweak pv = new Tweak();
            pv.Title = "Приватность: не показывать недавние файлы";
            pv.Desc = "Отключает недавние и часто используемые файлы и папки";
            pv.IsOn = delegate {
                int? a1 = Get(Exp, "ShowRecent"); int? a2 = Get(Exp, "ShowFrequent");
                return a1.HasValue && a1.Value == 0 && a2.HasValue && a2.Value == 0; };
            pv.On = delegate {
                Set(Exp, "ShowRecent", 0); Set(Exp, "ShowFrequent", 0);
                Set(Exp, "ShowCloudFilesInQuickAccess", 0); Set(Adv, "Start_TrackDocs", 0); };
            pv.Off = delegate {
                Set(Exp, "ShowRecent", 1); Set(Exp, "ShowFrequent", 1);
                Set(Exp, "ShowCloudFilesInQuickAccess", 1); Set(Adv, "Start_TrackDocs", 1); };
            l.Add(pv);

            Tweak m = new Tweak();
            m.Title = "Классическое контекстное меню";
            m.Desc = "Меню правой кнопки как в Windows 10, без пункта «Показать дополнительные параметры»";
            m.IsOn = delegate {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Cls + ClassicMenu + @"\InprocServer32")) { return k != null; } };
            m.On = delegate {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Cls + ClassicMenu + @"\InprocServer32")) { k.SetValue("", ""); } };
            m.Off = delegate { Registry.CurrentUser.DeleteSubKeyTree(Cls + ClassicMenu, false); };
            l.Add(m);

            return l;
        }
    }

    static class Loc
    {
        public static bool En;
        public static event Action Changed;
        static string[] keys;
        static readonly Dictionary<string, string> cache = new Dictionary<string, string>();

        static readonly Dictionary<string, string> D = new Dictionary<string, string>
        {
            { "Ошибка в программе:\r\n\r\n", "Program error:\r\n\r\n" },
            { "{0:N2} ГБ", "{0:N2} GB" },
            { "{0:N2} МБ", "{0:N2} MB" },
            { "{0:N0} КБ", "{0:N0} KB" },
            { "Папка %temp%", "%temp% folder" },
            { "Очистка диска (cleanmgr)", "Disk Cleanup (cleanmgr)" },
            { "Кэш обновлений Windows (остановит службы на время очистки)", "Windows Update cache (services will stop during cleanup)" },
            { "Кэш браузеров (Chrome, Edge, Brave, Firefox)", "Browser cache (Chrome, Edge, Brave, Firefox)" },
            { "Корзина (необратимо)", "Recycle Bin (irreversible)" },
            { "Кэш DNS", "DNS cache" },
            { "Кэш Microsoft Store (wsreset)", "Microsoft Store cache (wsreset)" },
            { "Кэш шейдеров (NVIDIA, AMD, DirectX)", "Shader cache (NVIDIA, AMD, DirectX)" },
            { "Отчёты об ошибках и дампы (необратимо)", "Error reports and dumps (irreversible)" },
            { "Кэш эскизов и значков", "Thumbnail and icon cache" },
            { "Не выбрано ни одного пункта.", "No items selected." },
            { "Готово", "Done" },
            { "Выполнено пунктов: {0}\r\nСвободно до: {1}\r\nСвободно после: {2}\r\nОсвобождено: {3}\r\nФайлы, занятые программами, были пропущены.", "Items completed: {0}\r\nFree before: {1}\r\nFree after: {2}\r\nFreed: {3}\r\nFiles in use by programs were skipped." },
            { "0 (заметных изменений нет)", "0 (no noticeable change)" },
            { "Загрузка: ", "Downloading: " },
            { "Контрольная сумма SHA-256 не совпала. Файл удалён.", "SHA-256 checksum mismatch. The file was deleted." },
            { "Контрольная сумма SHA-256 совпала.", "SHA-256 checksum matched." },
            { "GitHub не передал контрольную сумму, проверка пропущена.", "GitHub did not provide a checksum, verification skipped." },
            { "В релизе не найден zip-архив.", "No zip archive found in the release." },
            { "Распаковка...", "Extracting..." },
            { "Копирование в ", "Copying to " },
            { "Файлы не появились в ", "Files did not appear in " },
            { ". Вероятно, их удалил антивирус (WinDivert). Добавьте папку в исключения и повторите установку.", ". They were probably removed by antivirus (WinDivert). Add the folder to exclusions and install again." },
            { " установлен в ", " installed to " },
            { "\r\nЯрлык создан на рабочем столе.\r\nАнтивирус может ругаться на WinDivert - это компонент zapret.", "\r\nShortcut created on the desktop.\r\nAntivirus may flag WinDivert - it is a zapret component." },
            { "В релизе нет файла ", "The release has no file " },
            { "Файл не появился в ", "File did not appear in " },
            { ". Вероятно, его удалил антивирус. Добавьте папку в исключения и повторите установку.", ". It was probably removed by antivirus. Add the folder to exclusions and install again." },
            { " установлен: ", " installed: " },
            { "\r\nЯрлык создан на рабочем столе.", "\r\nShortcut created on the desktop." },
            { "zapret уже установлен, service.bat открыт.", "zapret is already installed, service.bat opened." },
            { "\r\nservice.bat открыт.", "\r\nservice.bat opened." },
            { "\r\nДальше: Run Tests -> подберите стратегию -> Install Service.", "\r\nNext: Run Tests -> choose a strategy -> Install Service." },
            { "TG WS Proxy уже установлен, запущен.", "TG WS Proxy is already installed and running." },
            { "\r\nTG WS Proxy запущен.", "\r\nTG WS Proxy started." },
            { "\r\nЗначок в трее: выберите \"Open in Telegram\".", "\r\nTray icon: choose \"Open in Telegram\"." },
            { "{0:0.#} ГБ", "{0:0.#} GB" },
            { "{0:0} МБ", "{0:0} MB" },
            { "{0:0.##} ТБ", "{0:0.##} TB" },
            { "{0:0} ГБ", "{0:0} GB" },
            { "DDR (тип не определён)", "DDR (type not detected)" },
            { "Процессор", "Processor" },
            { "{0} ({1} ядер, {2} потоков)", "{0} ({1} cores, {2} threads)" },
            { "Не удалось определить", "Could not detect" },
            { "Видеокарта", "Graphics card" },
            { "{0} ({1} видеопамяти)", "{0} ({1} VRAM)" },
            { "Оперативная память", "Memory (RAM)" },
            { "Модулей: {0}{1}", "Modules: {0}{1}" },
            { ", частота ", ", speed " },
            { " МГц", " MHz" },
            { "Накопители", "Storage drives" },
            { "Материнская плата", "Motherboard" },
            { "Облачное хранилище Microsoft, синхронизирует файлы", "Microsoft cloud storage, syncs files" },
            { "Мессенджер и видеозвонки для работы", "Messenger and video calls for work" },
            { "Магазин и библиотека игр", "Game store and library" },
            { "Магазин и лаунчер игр Epic", "Epic game store and launcher" },
            { "Голосовой и текстовый чат для игроков", "Voice and text chat for gamers" },
            { "Музыкальный сервис", "Music service" },
            { "Мессенджер", "Messenger" },
            { "Видеозвонки и сообщения", "Video calls and messages" },
            { "Видеоконференции", "Video conferencing" },
            { "Менеджер приложений Adobe", "Adobe app manager" },
            { "Фоновые службы программ Adobe", "Adobe background services" },
            { "Драйверы и оптимизация игр NVIDIA", "NVIDIA drivers and game optimization" },
            { "Служба драйверов видеокарты NVIDIA", "NVIDIA graphics driver service" },
            { "Диспетчер звука Realtek", "Realtek audio manager" },
            { "Драйвер звука или сети Realtek", "Realtek audio or network driver" },
            { "Безопасность Windows", "Windows Security" },
            { "Значок защиты Windows в трее", "Windows Security tray icon" },
            { "Быстрый запуск браузера Edge", "Edge browser fast startup" },
            { "Автообновление программ Google", "Google software auto-updater" },
            { "Google Диск", "Google Drive" },
            { "Облачное хранилище Google", "Google cloud storage" },
            { "Браузер Chrome", "Chrome browser" },
            { "Яндекс", "Yandex" },
            { "Браузер и сервисы Яндекса", "Yandex browser and services" },
            { "Настройка устройств Razer", "Razer device setup" },
            { "Управление подсветкой и устройствами Corsair", "Corsair lighting and device control" },
            { "Управление устройствами ASUS и ROG", "ASUS and ROG device control" },
            { "Медиаплеер Apple", "Apple media player" },
            { "Облачное хранилище", "Cloud storage" },
            { "Торрент-клиент", "Torrent client" },
            { "Мониторинг и разгон видеокарты", "Graphics card monitoring and overclocking" },
            { "Настройка мыши и клавиатуры Logitech", "Logitech mouse and keyboard setup" },
            { "Живые обои для рабочего стола", "Live desktop wallpaper" },
            { "Автообновление Java", "Java auto-updater" },
            { "Антивирус", "Antivirus" },
            { "Обход блокировок сайтов", "Website unblocking tool" },
            { "Файл программы не найден, запись можно отключить", "Program file not found, the entry can be disabled" },
            { "Программа от ", "Program by " },
            { "Фоновая программа, запускается вместе с Windows", "Background program, starts with Windows" },
            { "ЦП {0:0} с, ОЗУ {1:0} МБ", "CPU {0:0} s, RAM {1:0} MB" },
            { "по типу программы", "by program type" },
            { "по размеру файла {0:0.#} МБ", "by file size {0:0.#} MB" },
            { "Реестр, текущий пользователь", "Registry, current user" },
            { "Реестр, все пользователи", "Registry, all users" },
            { "Реестр, все пользователи, 32-бит", "Registry, all users, 32-bit" },
            { "Папка автозагрузки", "Startup folder" },
            { "Папка автозагрузки, все пользователи", "Startup folder, all users" },
            { "Не удалось создать схему питания.", "Failed to create the power plan." },
            { "Не удалось включить схему питания.", "Failed to enable the power plan." },
            { "Игровой режим Windows", "Windows Game Mode" },
            { "Выделяет больше ресурсов игре и ограничивает фоновые задачи", "Gives the game more resources and limits background tasks" },
            { "Схема питания «Высокая производительность»", "Power plan \"High performance\"" },
            { "Процессор не снижает частоту для экономии энергии", "The processor does not lower its frequency to save power" },
            { "Аппаратное планирование GPU", "Hardware-accelerated GPU scheduling" },
            { "Видеокарта сама управляет памятью, снижая нагрузку на процессор. Нужна перезагрузка", "The graphics card manages its own memory, reducing CPU load. Restart required" },
            { "Отключить запись игр (Xbox Game DVR)", "Disable game recording (Xbox Game DVR)" },
            { "Убирает фоновую запись видео и клипов, которая нагружает систему", "Removes background video and clip recording that loads the system" },
            { "Приоритет игр в планировщике", "Game priority in the scheduler" },
            { "Игры получают больше времени процессора и видеокарты. Прирост небольшой", "Games get more CPU and GPU time. Small gain" },
            { "Снять ограничение сетевого трафика", "Remove network throttling" },
            { "Отключает троттлинг сети в мультимедийном планировщике, помогает снизить задержки", "Disables network throttling in the multimedia scheduler, helps reduce latency" },
            { "Отключить ускорение мыши", "Disable mouse acceleration" },
            { "Курсор двигается линейно, удобно для шутеров. Вступает в силу после входа в систему", "The cursor moves linearly, good for shooters. Takes effect after sign-in" },
            { "Отключить прозрачность Windows", "Disable Windows transparency" },
            { "Убирает эффекты размытия, немного разгружает видеокарту", "Removes blur effects, slightly relieves the graphics card" },
            { "Отключить анимации окон", "Disable window animations" },
            { "Окна и панель задач открываются без плавных переходов", "Windows and the taskbar open without smooth transitions" },
            { "Запретить фоновую работу приложений", "Disable background apps" },
            { "Магазинные приложения не работают в фоне и не расходуют ресурсы", "Store apps do not run in the background or use resources" },
            { "Да, Windows активирована", "Yes, Windows is activated" },
            { "Нет, Windows не активирована", "No, Windows is not activated" },
            { "Нет, льготный период первоначальной установки", "No, initial installation grace period" },
            { "Нет, льготный период (временная лицензия)", "No, grace period (temporary license)" },
            { "Нет, лицензия не прошла проверку подлинности", "No, license failed genuine validation" },
            { "Нет, требуется активация", "No, activation required" },
            { "Да, расширенный льготный период", "Yes, extended grace period" },
            { "Статус лицензии: ", "License status: " },
            { "(сборка ", "(build " },
            { "64-разрядная", "64-bit" },
            { "32-разрядная", "32-bit" },
            { " операционная система, процессор ", " operating system, processor " },
            { "Имя должно содержать от 1 до 15 символов.", "The name must be 1 to 15 characters long." },
            { "Допустимы только латинские буквы, цифры и дефис.", "Only Latin letters, digits and hyphens are allowed." },
            { "Имя не должно начинаться или заканчиваться дефисом.", "The name must not start or end with a hyphen." },
            { "Имя не может состоять только из цифр.", "The name cannot consist only of digits." },
            { "Открывать Проводник в «Этот компьютер»", "Open File Explorer to \"This PC\"" },
            { "Вместо раздела «Главная» при запуске откроются диски и папки", "Instead of \"Home\", File Explorer opens with drives and folders" },
            { "Скрыть кнопку «Главная»", "Hide the \"Home\" button" },
            { "Убирает пункт «Главная» из панели навигации", "Removes \"Home\" from the navigation pane" },
            { "Скрыть кнопку «Галерея»", "Hide the \"Gallery\" button" },
            { "Убирает пункт «Галерея» из панели навигации", "Removes \"Gallery\" from the navigation pane" },
            { "Скрыть кнопку «Сеть»", "Hide the \"Network\" button" },
            { "Убирает пункт «Сеть» из панели навигации", "Removes \"Network\" from the navigation pane" },
            { "Показывать «Корзину» в панели навигации", "Show \"Recycle Bin\" in the navigation pane" },
            { "Добавляет корзину в левую панель Проводника", "Adds the Recycle Bin to the left pane of File Explorer" },
            { "Скрыть значок «Корзина» на рабочем столе", "Hide the Recycle Bin icon on the desktop" },
            { "Рабочий стол остаётся без значка корзины", "The desktop stays without a Recycle Bin icon" },
            { "Компактный вид", "Compact view" },
            { "Уменьшает отступы между элементами в списках Проводника", "Reduces spacing between items in File Explorer lists" },
            { "Приватность: не показывать недавние файлы", "Privacy: do not show recent files" },
            { "Отключает недавние и часто используемые файлы и папки", "Turns off recent and frequently used files and folders" },
            { "Классическое контекстное меню", "Classic context menu" },
            { "Меню правой кнопки как в Windows 10, без пункта «Показать дополнительные параметры»", "Right-click menu like Windows 10, without \"Show more options\"" },
            { "Временные файлы пользователя", "User temporary files" },
            { "Остатки работы программ в папке %temp%", "Leftovers of programs in the %temp% folder" },
            { "Временные файлы Windows", "Windows temporary files" },
            { "Системная папка Windows\\Temp", "Windows system folder Windows\\Temp" },
            { "Очистка диска", "Disk Cleanup" },
            { "Встроенная утилита Windows: эскизы, отчёты, файлы установки", "Built-in Windows utility: thumbnails, reports, setup files" },
            { "Кэш обновлений Windows", "Windows Update cache" },
            { "Скачанные файлы обновлений. На время очистки службы остановятся", "Downloaded update files. Services will stop during cleanup" },
            { "Кэш быстрого запуска программ", "Fast program launch cache" },
            { "Кэш браузеров", "Browser cache" },
            { "Chrome, Edge, Brave и Firefox. Пароли и сессии останутся", "Chrome, Edge, Brave and Firefox. Passwords and sessions are kept" },
            { "Корзина", "Recycle Bin" },
            { "Удаляется безвозвратно и в «Выбрать всё» не входит", "Deleted permanently and not included in \"Select all\"" },
            { "Сбрасывает сохранённые адреса сайтов", "Resets saved website addresses" },
            { "Кэш Microsoft Store", "Microsoft Store cache" },
            { "Поможет, если магазин работает со сбоями", "Helps if the store is malfunctioning" },
            { "Кэш шейдеров", "Shader cache" },
            { "NVIDIA, AMD и DirectX. Игры пересоберут его сами", "NVIDIA, AMD and DirectX. Games will rebuild it themselves" },
            { "Отчёты об ошибках и дампы", "Error reports and dumps" },
            { "После удаления причины сбоев разобрать не получится", "After deletion the causes of crashes cannot be analyzed" },
            { "Миниатюры файлов в Проводнике", "File thumbnails in File Explorer" },
            { "Программа запущена.", "Program started." },
            { "Порядок на вашем ПК", "Order on your PC" },
            { "Приветствие", "Welcome" },
            { "Очистка Windows", "Windows Cleanup" },
            { "Настройка проводника", "File Explorer settings" },
            { "Автозагрузка", "Startup" },
            { "Оптимизация", "Optimization" },
            { "Запущено от администратора", "Running as administrator" },
            { "Переместить выше", "Move up" },
            { "Переместить ниже", "Move down" },
            { "Сбросить порядок", "Reset order" },
            { "Готово к работе", "Ready" },
            { "Показать журнал", "Show log" },
            { "Скрыть журнал", "Hide log" },
            { "Выберите, что удалить. Файлы, занятые программами, пропускаются автоматически.", "Choose what to delete. Files in use by programs are skipped automatically." },
            { "Название", "Name" },
            { "Описание", "Description" },
            { "Выбрать всё, кроме корзины", "Select all except Recycle Bin" },
            { "Снять выбор", "Clear selection" },
            { "Очистить", "Clean" },
            { "Отметьте хотя бы один пункт.", "Select at least one item." },
            { "Корзина будет очищена безвозвратно. Продолжить?", "The Recycle Bin will be emptied permanently. Continue?" },
            { "Очистка: ", "Cleanup: " },
            { "Запуск и управление уже установленными zapret и TG WS Proxy.", "Launch and manage the installed zapret and TG WS Proxy." },
            { "Zapret для YouTube и Discord", "Zapret for YouTube and Discord" },
            { "Проект zapret-discord-youtube (Flowseal). Папка установки: C:\\zapret", "Project zapret-discord-youtube (Flowseal). Install folder: C:\\zapret" },
            { "Открыть service.bat", "Open service.bat" },
            { "zapret: открыть service.bat", "zapret: open service.bat" },
            { "TG WS Proxy для Telegram", "TG WS Proxy for Telegram" },
            { "Локальный MTProto-прокси (Flowseal). Папка установки: C:\\TgWsProxy", "Local MTProto proxy (Flowseal). Install folder: C:\\TgWsProxy" },
            { "Запустить", "Launch" },
            { "TG WS Proxy: запуск", "TG WS Proxy: launch" },
            { "Открыть страницы проектов на GitHub", "Open project pages on GitHub" },
            { "Открыты страницы проектов на GitHub.", "Project pages on GitHub opened." },
            { "Краткая сводка о комплектующих вашего компьютера.", "Quick summary of your computer hardware." },
            { "Обновить", "Refresh" },
            { "О системе", "About system" },
            { "Считываю данные...", "Reading data..." },
            { "Ссылка на драйвер", "Driver link" },
            { "Не удалось открыть ссылку: ", "Could not open the link: " },
            { "Не удалось получить данные о комплектующих.", "Could not get hardware data." },
            { "PC Config: данные о комплектующих обновлены.", "PC Config: hardware data refreshed." },
            { "Выпуск Windows", "Windows edition" },
            { "Версия", "Version" },
            { "Лицензия активирована", "License activated" },
            { "Тип системы", "System type" },
            { "Имя устройства", "Device name" },
            { "Считываю...", "Reading..." },
            { "Переименовать", "Rename" },
            { "Новое имя вступит в силу после перезагрузки компьютера.", "The new name takes effect after the computer restarts." },
            { "Изменить имя устройства на «", "Change the device name to \"" },
            { "Имя устройства изменено на ", "Device name changed to " },
            { ". Требуется перезагрузка.", ". Restart required." },
            { "Имя изменено. Перезагрузите компьютер, чтобы оно вступило в силу.", "Name changed. Restart the computer for it to take effect." },
            { "Не удалось изменить имя: ", "Could not change the name: " },
            { "Да", "Yes" },
            { "Добро пожаловать в PC Boost", "Welcome to PC Boost" },
            { "Очистка, оптимизация, мониторинг, оверлей и скриншоты в одном приложении.", "Cleanup, optimization, monitoring, overlay and screenshots in one app." },
            { "ДЛЯ ЧЕГО НУЖНА ПРОГРАММА", "WHAT THE PROGRAM IS FOR" },
            { "PC Boost собирает в одном окне то, что обычно приходится искать в настройках", "PC Boost brings together in one window what you usually have to look for in the settings of" },
            { "Windows и сторонних утилитах: очистку, оптимизацию и настройку системы.", "Windows and third-party tools: cleanup, optimization and system setup." },
            { "Всё работает локально на вашем компьютере, без регистрации и учётных записей.", "Everything works locally on your computer, with no sign-up or accounts." },
            { "ЧЕМ ОНА ПОМОЖЕТ", "HOW IT HELPS" },
            { "Освободит место на диске: удалит временные файлы и системный мусор.", "Frees up disk space: removes temporary files and system junk." },
            { "Ускорит работу ПК: уберёт лишнее из автозагрузки, включит игровые настройки.", "Speeds up your PC: removes the unnecessary from startup, enables gaming settings." },
            { "Покажет характеристики ПК и подскажет, где скачать драйверы для ваших комплектующих.", "Shows your PC specifications and tells you where to download drivers for your components." },
            { "Поможет настроить Проводник под вас и запустит zapret и TG WS Proxy для YouTube,", "Helps you set up File Explorer your way and launches zapret and TG WS Proxy for YouTube," },
            { "Discord и Telegram.", "Discord and Telegram." },
            { "КАК ПОЛЬЗОВАТЬСЯ", "HOW TO USE" },
            { "Выберите раздел слева, отметьте нужное и нажмите кнопку действия :)", "Choose a section on the left, tick what you need and press the action button :)" },
            { "Отключите лишнее, чтобы Windows загружалась быстрее. Нагрузка оценивается приблизительно.", "Turn off the unnecessary so Windows starts faster. Load is estimated approximately." },
            { "●  Сильная нагрузка", "●  Heavy load" },
            { "●  Средняя нагрузка", "●  Medium load" },
            { "●  Малая нагрузка", "●  Light load" },
            { "Считываю список...", "Reading the list..." },
            { "Сильная нагрузка", "Heavy load" },
            { "Средняя нагрузка", "Medium load" },
            { "Малая нагрузка", "Light load" },
            { "Включено", "Enabled" },
            { "Отключено", "Disabled" },
            { "Автозагрузка включена: ", "Startup enabled: " },
            { "Автозагрузка отключена: ", "Startup disabled: " },
            { "Ошибка: ", "Error: " },
            { "Не удалось получить список автозагрузки.", "Could not get the startup list." },
            { "В автозагрузке пока ничего нет.", "There is nothing in startup yet." },
            { "Автозагрузка: найдено программ — ", "Startup: programs found - " },
            { "Настройка производительности для игр и повседневной работы. Пункты применяются сразу, для части нужна перезагрузка.", "Performance settings for gaming and everyday work. Items apply immediately, some need a restart." },
            { "Сохранено: ", "Saved: " },
            { "Включено: ", "Enabled: " },
            { "Отключено: ", "Disabled: " },
            { "Включить всё", "Enable all" },
            { "Вернуть по умолчанию", "Restore defaults" },
            { "Все пункты включены.", "All items enabled." },
            { "Все пункты возвращены по умолчанию.", "All items restored to defaults." },
            { " Ошибок: ", " Errors: " },
            { "Каждый пункт применяется сразу. Чтобы изменения вступили в силу, перезапустите Проводник.", "Each item applies immediately. Restart File Explorer for the changes to take effect." },
            { "Перезапустить Проводник", "Restart File Explorer" },
            { "Перезапуск Проводника", "Restarting File Explorer" },
            { "Закрываю Проводник", "Closing File Explorer" },
            { "Жду запуска Проводника", "Waiting for File Explorer to start" },
            { "Проводник перезапущен.", "File Explorer restarted." },
            { "Завершено", "Completed" },
            { "Освобождено", "Freed" },
            { "Ошибка", "Error" },
            { "Работаю, это займёт немного времени...", "Working, this will take a moment..." },
            { "Старт: ", "Start: " },
            { "Загрузка", "Downloading" },
            { "Итог:\r\n", "Result:\r\n" },
            { " ГБ", " GB" },
            { " МБ", " MB" },
            { " КБ", " KB" },
            { " ТБ", " TB" },
            { " ядер, ", " cores, " },
            { " потоков)", " threads)" },
            { " видеопамяти)", " VRAM)" },
            { "Модулей: ", "Modules: " },
            { "ЦП ", "CPU " },
            { " с, ОЗУ ", " s, RAM " },
            { "Выполнено пунктов: ", "Items completed: " },
            { "Свободно до: ", "Free before: " },
            { "Свободно после: ", "Free after: " },
            { "Освобождено: ", "Freed: " },
            { "Файлы, занятые программами, были пропущены.", "Files in use by programs were skipped." },
            { "по размеру файла ", "by file size " },
            { "Стиль: ", "Style: " },
            { "Текущий", "Current" },
            { "Тёмный", "Dark" },
            { "Светлый", "Light" },
            { "Мониторинг", "Monitoring" },
            { "Загрузка процессора и оперативной памяти в реальном времени.", "Real-time CPU and memory usage." },
            { "Потоков: ", "Threads: " },
            { "Занято ", "Used " },
            { " из ", " of " },
            { "ОЗУ", "RAM" },
            { "Фильтр:", "Filter:" },
            { "Видеопамять: ", "VRAM: " },
            { "Частота: ", "Frequency: " },
            { " ГГц", " GHz" },
            { "н/д", "n/a" },
            { "Температура: ", "Temperature: " },
            { "Загрузка GPU: ", "GPU load: " },
            { "Загрузка, частота и температура процессора, память и видеокарта в реальном времени.", "CPU load, frequency and temperature, memory and graphics card in real time." },
            { "Будим хомяков в системном блоке...", "Waking up the hamsters inside the PC..." },
            { "Протираем пыль с процессора...", "Dusting off the processor..." },
            { "Ищем носок, потерянный в реестре...", "Looking for a sock lost in the registry..." },
            { "Спрашиваем у кота, что у вас под капотом...", "Asking the cat what is under your hood..." },
            { "Завариваем чай, пока Windows думает...", "Making tea while Windows thinks..." },
            { "Пересчитываем мегагерцы по головам...", "Counting megahertz one by one..." },
            { "Уговариваем Windows поделиться секретами...", "Persuading Windows to share its secrets..." },
            { "Греем биты до комнатной температуры...", "Warming the bits up to room temperature..." },
            { "Очистка завершена", "Cleanup complete" },
            { "Удалено файлов: ", "Files removed: " },
            { "Размер: ", "Size: " },
            { "Освобождено на диске: ", "Freed on disk: " },
            { "Файлы встроенной «Очистки диска» в подсчёт не входят.", "Files removed by the built-in Disk Cleanup are not counted." },
            { "Оверлей", "Overlay" },
            { "Оверлей включён.", "Overlay on." },
            { "Оверлей выключен.", "Overlay off." },
            { "Не удалось назначить сочетание: ", "Could not assign the shortcut: " },
            { "Горячая клавиша:", "Hotkey:" },
            { "Нажмите сочетание…", "Press a combination…" },
            { "Сбросить", "Reset" },
            { "Сочетание занято другой программой.", "The shortcut is used by another program." },
            { "Нужна клавиша Ctrl, Alt или Shift (либо F1–F12).", "Use Ctrl, Alt or Shift (or F1–F12)." },
            { "Горячая клавиша изменена", "Hotkey changed" },
            { "Не задано", "Not set" },
            { "Модель", "Model" },
            { "Ядра / потоки", "Cores / threads" },
            { "Макс. частота", "Max clock" },
            { "Кэш L2", "L2 cache" },
            { "Кэш L3", "L3 cache" },
            { "Сокет", "Socket" },
            { "Виртуализация", "Virtualization" },
            { "Производитель карты", "Card vendor" },
            { "Драйвер", "Driver" },
            { "Разрешение", "Resolution" },
            { "Видеокарт в системе", "Graphics adapters" },
            { "Объём", "Capacity" },
            { "Тип", "Type" },
            { "Частота", "Speed" },
            { "Занято слотов", "Slots used" },
            { "Максимум платы", "Board maximum" },
            { "Производитель", "Manufacturer" },
            { "Версия платы", "Board revision" },
            { "Текущая частота", "Current clock" },
            { "Температура", "Temperature" },
            { "Занято видеопамяти", "VRAM in use" },
            { "Блок питания", "Power supply" },
            { "Не определяется автоматически", "Not detected automatically" },
            { "Питание: от сети", "Power: AC" },
            { "Питание: от батареи", "Power: battery" },
            { "Батарея: {0}%", "Battery: {0}%" },
            { "Windows не отдаёт данные о блоке питания у настольных ПК. Укажите модель вручную.", "Windows does not report power supply data on desktop PCs. Enter the model manually." },
            { "Указать модель блока питания", "Set power supply model" },
            { "Укажите модель или мощность блока питания", "Enter the power supply model or wattage" },
            { "Скачать драйвер", "Download driver" },
            { "Нажмите, чтобы указать модель", "Click to set the model" },
            { "Схема компьютера", "PC diagram" },
            { "Наведите на деталь или карточку. Нажмите, чтобы увидеть подробности.", "Hover a part or a card. Click for details." },
            { "Нет данных", "No data" },
            { "Открыть страницу драйвера", "Open driver page" },
            { "БП", "PSU" },
            { "Все параметры выключены", "All options off" },
            { "Все параметры включены", "All options on" },
            { "Проводник", "Explorer" },
            { "Галерея", "Gallery" },
            { "Сеть", "Network" },
            { "Быстрый доступ", "Quick access" },
            { "Недавние файлы", "Recent files" },
            { "Документы", "Documents" },
            { "Изображения", "Pictures" },
            { "Устройства и диски", "Devices and drives" },
            { "Данные (D:)", "Data (D:)" },
            { "Недавние файлы скрыты", "Recent files hidden" },
            { "Вставить", "Paste" },
            { "Удалить", "Delete" },
            { "Отправить", "Send to" },
            { "Свойства", "Properties" },
            { "Открыть в новом окне", "Open in new window" },
            { "Показать дополнительные параметры", "Show more options" },
            { "наработка: нет данных", "power-on time: no data" },
            { "Здоровье дисков (SMART)", "Disk health (SMART)" },
            { "Исправен", "Healthy" },
            { "Предупреждение", "Warning" },
            { "Неисправен", "Unhealthy" },
            { "Не определено", "Unknown" },
            { "износ {0}%", "wear {0}%" },
            { "наработка {0:N0} ч", "power-on {0:N0} h" },
            { "ошибки чтения {0}, записи {1}", "read errors {0}, write errors {1}" },
            { "Подробные данные недоступны (контроллер не отдаёт SMART)", "Detailed data unavailable (controller does not report SMART)" },
            { "Внимание: диск сообщает о скором отказе", "Warning: a drive reports imminent failure" },
            { "Не удалось получить данные SMART", "Could not read SMART data" },
            { "ПРОЦЕССОР", "PROCESSOR" },
            { "ОПЕРАТИВНАЯ ПАМЯТЬ", "MEMORY" },
            { "ВИДЕОКАРТА", "GRAPHICS CARD" },
            { "СЕТЬ", "NETWORK" },
            { "МБ", "MB" },
            { "{0:N0} МБ ≈ {1:N1} ГБ", "{0:N0} MB ≈ {1:N1} GB" },
            { "Занято {0:N0} из {1:N0} МБ", "Used {0:N0} of {1:N0} MB" },
            { "Пик: {0:N0} МБ", "Peak: {0:N0} MB" },
            { "Сейчас используется", "In use now" },
            { "Свободно {0:N0} ГБ · ОЗУ {1:N1} ГБ", "Free {0:N0} GB · RAM {1:N1} GB" },
            { "Режим:", "Mode:" },
            { "Файл:", "File:" },
            { "Размер: {0} МБ · пик {1} МБ", "Size: {0} MB · peak {1} MB" },
            { "Изменения вступят в силу после перезагрузки Windows.", "Changes take effect after Windows restarts." },
            { "Начальный размер", "Initial size" },
            { "Максимальный размер", "Maximum size" },
            { "Файл подкачки", "Page file" },
            { "Выберите режим и размер виртуальной памяти. Изменения вступают в силу после перезагрузки.", "Choose the mode and size of virtual memory. Changes take effect after a restart." },
            { "РЕЖИМ", "MODE" },
            { "ПАРАМЕТРЫ", "SETTINGS" },
            { "СЕЙЧАС В СИСТЕМЕ", "CURRENT STATE" },
            { "Свой размер", "Custom size" },
            { "Отключить", "Disable" },
            { "Windows сама выбирает размер файла. Подходит большинству ПК.", "Windows picks the size automatically. Best for most PCs." },
            { "Вы задаёте начальный и максимальный размер на выбранном диске.", "You set the initial and maximum size on the selected drive." },
            { "Не рекомендуется: возможны сбои программ и нет аварийного дампа.", "Not recommended: apps may crash and no crash dump is saved." },
            { "Диск:", "Drive:" },
            { "Начальный размер, МБ:", "Initial size, MB:" },
            { "Максимальный размер, МБ:", "Maximum size, MB:" },
            { "Рекомендуемый", "Recommended" },
            { "Совет Microsoft: начальный размер 1,5 × ОЗУ, максимум до 3 × ОЗУ.", "Microsoft tip: initial size 1.5 × RAM, maximum up to 3 × RAM." },
            { "Параметры размера доступны только в режиме «Свой размер».", "Size options are available only in Custom size mode." },
            { "Применить", "Apply" },
            { "Отменить изменения", "Discard changes" },
            { "{0:N0} ГБ", "{0:N0} GB" },
            { "ОЗУ: {0:N1} ГБ", "RAM: {0:N1} GB" },
            { "Авто (системный размер)", "Auto (system managed)" },
            { "Отключён", "Disabled" },
            { "Режим в настройках:", "Configured mode:" },
            { "Файл подкачки сейчас не используется.", "The page file is not in use right now." },
            { "размер {0} МБ, занято {1} МБ, пик {2} МБ", "size {0} MB, used {1} MB, peak {2} MB" },
            { "Без файла подкачки программы могут вылетать при нехватке памяти, а Windows не сохранит аварийный дамп. Всё равно отключить?", "Without a page file apps may crash when memory runs out, and Windows cannot save a crash dump. Disable it anyway?" },
            { "Отключить файл подкачки", "Disable page file" },
            { "Не найден подходящий диск.", "No suitable drive found." },
            { "Начальный размер должен быть не меньше 256 МБ.", "The initial size must be at least 256 MB." },
            { "Максимальный размер не может быть меньше начального.", "The maximum size cannot be smaller than the initial size." },
            { "На выбранном диске недостаточно свободного места для такого размера.", "Not enough free space on the selected drive for this size." },
            { "Настройки сохранены. Они вступят в силу после перезагрузки. Перезагрузить компьютер сейчас?", "Settings saved. They take effect after a restart. Restart the computer now?" },
            { "Настройки файла подкачки сохранены. Нужна перезагрузка.", "Page file settings saved. A restart is required." },
            { "Не удалось сохранить настройки: ", "Failed to save settings: " },
            { "Файл подкачки: настройки записаны", "Page file: settings written" },
            { "Как получить вебхук Discord:\n1. Откройте сервер → Настройки сервера → Интеграции → Вебхуки.\n2. Нажмите «Новый вебхук» («Создать вебхук»).\n3. Выберите канал, куда будут приходить снимки.\n4. Нажмите «Копировать URL вебхука» и вставьте сюда.\nНужно право «Управление вебхуками».", "How to get a Discord webhook:\n1. Open your server → Server Settings → Integrations → Webhooks.\n2. Click New Webhook (Create Webhook).\n3. Choose the channel where screenshots will be posted.\n4. Click Copy Webhook URL and paste it here.\nYou need the Manage Webhooks permission." },
            { "Как получить токен бота Telegram:\n1. В Telegram откройте @BotFather.\n2. Отправьте команду /newbot.\n3. Введите имя бота и его логин (должен заканчиваться на bot).\n4. BotFather пришлёт токен вида 123456789:AAH... — вставьте его сюда.\nНикому не показывайте токен.", "How to get a Telegram bot token:\n1. In Telegram, open @BotFather.\n2. Send the /newbot command.\n3. Enter a bot name and a username (must end in bot).\n4. BotFather replies with a token like 123456789:AAH... - paste it here.\nNever share the token." },
            { "Как узнать ID чата:\n1. Откройте своего бота, нажмите «Старт» и отправьте ему любое сообщение.\n2. В браузере откройте адрес\nhttps://api.telegram.org/bot<ТОКЕН>/getUpdates\n(вместо <ТОКЕН> подставьте токен бота).\n3. Найдите в ответе \"chat\":{\"id\": ... } — это число и есть ID.\nДля группы или канала добавьте бота в чат (в канале — администратором),\nнапишите там сообщение и найдите ID так же. У групп он отрицательный.", "How to find the chat ID:\n1. Open your bot, press Start and send it any message.\n2. In a browser, open\nhttps://api.telegram.org/bot<TOKEN>/getUpdates\n(replace <TOKEN> with your bot token).\n3. Find \"chat\":{\"id\": ... } in the reply - that number is the ID.\nFor a group or channel, add the bot to the chat (as an admin in a channel),\npost a message there and find the ID the same way. Groups have negative IDs." },
            { "ЧТО ВНУТРИ", "WHAT'S INSIDE" },
            { "ОВЕРЛЕЙ ПОВЕРХ ИГР", "GAME OVERLAY" },
            { "СКРИНШОТЫ", "SCREENSHOTS" },
            { "Windows и сторонних утилитах: очистку, оптимизацию, мониторинг, оверлей и скриншоты.", "of Windows and third-party tools: cleanup, optimization, monitoring, overlay and screenshots." },
            { "Очистка Windows и Оптимизация: освободят место и ускорят систему.", "Windows Cleanup and Optimization: free up space and speed up the system." },
            { "Автозагрузка и Настройка проводника: уберут лишнее и настроят Windows под вас.", "Startup and Explorer settings: remove the extras and tune Windows to your taste." },
            { "PC Config: характеристики ПК и ссылки на драйверы для ваших комплектующих.", "PC Config: PC specs and driver links for your components." },
            { "Мониторинг: загрузка и температуры в реальном времени, с фильтрами.", "Monitoring: live load and temperatures, with filters." },
            { "YouTube, Discord, Telegram: запуск zapret и TG WS Proxy.", "YouTube, Discord, Telegram: launch zapret and TG WS Proxy." },
            { "Показывает FPS, время кадра, загрузку и температуры прямо поверх игры.", "Shows FPS, frame time, load and temperatures right on top of the game." },
            { "Выбирайте до 17 показателей, положение, размер, прозрачность и фон.", "Choose up to 17 metrics, position, size, opacity and background." },
            { "Включение и выключение по горячей клавише, которую можно изменить.", "Turn it on and off with a hotkey that you can change." },
            { "Выделите область мышью и сразу рисуйте на снимке: перо, маркер, стрелка,", "Select an area with the mouse and draw right on the capture: pen, marker, arrow," },
            { "рамка, текст и размытие. Снимок можно сохранить в PNG, JPG или PDF,", "frame, text and blur. Save the capture as PNG, JPG or PDF," },
            { "скопировать, распечатать или отправить в Telegram и Discord.", "copy it, print it or send it to Telegram and Discord." },
            { "Быстрый снимок сразу сохраняет весь экран в папку. Сочетания клавиш", "Quick capture saves the whole screen to the folder at once. Hotkeys" },
            { "для снимков по умолчанию не заданы: назначьте их на вкладке Скриншот.", "for captures are not set by default: assign them on the Printscreen tab." },
            { "Порядок разделов можно менять: перетащите пункт меню или нажмите на нём правой кнопкой.", "You can reorder sections: drag a menu item or right-click it." },
            { "Кнопка Стиль меняет оформление, кнопка ENG переключает язык интерфейса.", "The Style button changes the look, the ENG button switches the interface language." },
            { "Скриншот сохранён", "Screenshot saved" },
            { "Открыть PC Boost", "Open PC Boost" },
            { "Скриншот области", "Area screenshot" },
            { "Быстрый снимок", "Quick capture" },
            { "При закрытии окна", "When closing the window" },
            { "Сворачивать в трей", "Minimize to tray" },
            { "Закрывать программу", "Exit the program" },
            { "Выход", "Exit" },
            { "Программа продолжает работать в трее.", "The program keeps running in the tray." },
            { "Как закрывать приложение?", "How should the app close?" },
            { "Можно свернуть программу в трей: горячие клавиши и оверлей продолжат работать. Или закрыть её полностью.", "You can minimize to the tray so hotkeys and the overlay keep working, or close the program completely." },
            { "Запомнить мой выбор", "Remember my choice" },
            { "Свернуть в трей", "Minimize to tray" },
            { "Закрыть приложение", "Close the app" },
            { "Страница PDF:", "PDF page:" },
            { "Качество JPG и PDF:", "JPG and PDF quality:" },
            { "Среднее", "Medium" },
            { "Низкое", "Low" },
            { "Снимок области:", "Area capture:" },
            { "Быстрый снимок:", "Quick capture:" },
            { "Быстрый снимок сразу сохраняет весь экран в папку, без окон. Backspace при выборе сочетания очищает бинд.", "Quick capture saves the whole screen to the folder instantly, with no windows. Backspace while choosing a shortcut clears it." },
            { "Выделите область мышью. Esc — отмена.", "Select an area with the mouse. Esc to cancel." },
            { "Сочетание уже используется для другой функции.", "This shortcut is already used by another function." },
            { "Скриншот", "Printscreen" },
            { "Выделите область: рисуйте, сохраняйте, печатайте и отправляйте прямо на снимке.", "Select an area: draw, save, print and send right on the capture." },
            { "Снимок области", "Capture area" },
            { "Весь экран", "Full screen" },
            { "СОХРАНЕНИЕ", "SAVING" },
            { "ОТПРАВКА", "SENDING" },
            { "Папка:", "Folder:" },
            { "Формат:", "Format:" },
            { "Вебхук Discord:", "Discord webhook:" },
            { "Токен бота Telegram:", "Telegram bot token:" },
            { "ID чата Telegram:", "Telegram chat ID:" },
            { "Данные для отправки хранятся на этом ПК в зашифрованном виде.", "Sending credentials are stored on this PC in encrypted form." },
            { "Маркер", "Marker" },
            { "Стрелка", "Arrow" },
            { "Рамка", "Frame" },
            { "Текст", "Text" },
            { "Размытие", "Blur" },
            { "Отменить", "Undo" },
            { "Повторить", "Redo" },
            { "Толщина: ", "Width: " },
            { "Сохранить", "Save" },
            { "Копировать", "Copy" },
            { "Печать", "Print" },
            { "В Telegram", "To Telegram" },
            { "В Discord", "To Discord" },
            { "Закрыть", "Close" },
            { "Скриншот скопирован в буфер.", "Screenshot copied to clipboard." },
            { "Отправляю…", "Sending…" },
            { "Отправлено.", "Sent." },
            { "Ошибка отправки: ", "Send error: " },
            { "Укажите токен и ID чата Telegram во вкладке «Скриншот».", "Set the Telegram token and chat ID in the Printscreen tab." },
            { "Укажите вебхук Discord во вкладке «Скриншот».", "Set the Discord webhook in the Printscreen tab." },
            { "Введите текст", "Enter text" },
            { "ОК", "OK" },
            { "Отмена", "Cancel" },
            { "Не удалось сохранить: ", "Could not save: " },
            { "Сочетание уже используется для оверлея.", "This shortcut is already used by the overlay." },
            { "Сочетание уже используется для скриншота.", "This shortcut is already used by the screenshot." },
            { "Не удалось запустить сбор FPS: ", "Could not start FPS capture: " },
            { " мс", " ms" },
            { "Выберите, что показывать поверх игры. Включение и выключение — по горячей клавише.", "Choose what to show on top of the game. Toggle with the hotkey." },
            { "Показывать оверлей", "Show overlay" },
            { "Сочетание клавиш можно изменить ниже", "The key combination can be changed below" },
            { "Кадров в секунду в активной игре", "Frames per second in the active game" },
            { "Время кадра", "Frame time" },
            { "Сколько миллисекунд занимает один кадр", "How many milliseconds one frame takes" },
            { "Загрузка процессора", "CPU load" },
            { "Процент загрузки ЦП", "CPU usage percentage" },
            { "Частота процессора", "CPU frequency" },
            { "Текущая частота в ГГц", "Current frequency in GHz" },
            { "Температура процессора", "CPU temperature" },
            { "Если Windows её отдаёт", "If Windows provides it" },
            { "Занято из общего объёма", "Used out of total" },
            { "Частота памяти", "Memory frequency" },
            { "Рабочая частота модулей ОЗУ", "Operating frequency of RAM modules" },
            { "Загрузка видеокарты", "GPU load" },
            { "Только для NVIDIA", "NVIDIA only" },
            { "Видеопамять", "Video memory" },
            { "Температура видеокарты", "GPU temperature" },
            { "ПОКАЗАТЕЛИ", "METRICS" },
            { "ВНЕШНИЙ ВИД", "APPEARANCE" },
            { "Положение", "Position" },
            { "Слева сверху", "Top left" },
            { "Справа сверху", "Top right" },
            { "Слева снизу", "Bottom left" },
            { "Справа снизу", "Bottom right" },
            { "Размер", "Size" },
            { "Мелкий", "Small" },
            { "Средний", "Medium" },
            { "Крупный", "Large" },
            { "Прозрачность", "Transparency" },
            { "Прозрачный", "Transparent" },
            { "Обычный", "Normal" },
            { "Плотный", "Solid" },
            { "Нет выбранных показателей", "No metrics selected" },
            { "Средний FPS", "Average FPS" },
            { "Среднее за последние минуты игры", "Average over the last minutes of play" },
            { "Минимальный FPS", "Minimum FPS" },
            { "Самое низкое значение за секунду", "Lowest per-second value" },
            { "Частота самых медленных 1% кадров", "Frame rate of the slowest 1% of frames" },
            { "График FPS", "FPS graph" },
            { "Динамика частоты кадров за минуту", "Frame rate over the last minute" },
            { "Скорость сети", "Network speed" },
            { "Скорость загрузки и отдачи", "Download and upload speed" },
            { " МБ/с", " MB/s" },
            { " КБ/с", " KB/s" },
            { "Фон оверлея", "Overlay background" },
            { "С фоном", "With background" },
            { "Без фона", "No background" },
            { "График времени кадра", "Frame time graph" },
            { "Столбцы показывают худший кадр секунды, линия — средний", "Bars show the worst frame of each second, the line is the average" },
            { "Статтеры", "Stutters" },
            { "Число рывков за минуту и самый долгий кадр", "Number of stutters in the last minute and the longest frame" },
            { " за мин", " per min" },
            { "макс ", "max " },
            { "Отключить всё, кроме FPS", "Disable all except FPS" },
            { "нет PawnIO", "no PawnIO" },
            { "нет библиотеки", "no library" },
            { "ошибка библиотеки", "library error" },
            { "нет данных", "no data" },
            { "Подготовка PC Boost", "Preparing PC Boost" },
            { "Первый запуск: проверяю необходимые компоненты. Это займёт меньше минуты.", "First launch: checking required components. This takes under a minute." },
            { "Проверка Windows и прав доступа", "Checking Windows and permissions" },
            { "Проверка .NET Framework", "Checking .NET Framework" },
            { "Проверка службы WMI", "Checking WMI service" },
            { "Подготовка папок данных", "Preparing data folders" },
            { "Проверка библиотеки датчиков", "Checking sensor library" },
            { "Загрузка библиотеки датчиков", "Downloading sensor library" },
            { "Распаковка библиотеки датчиков", "Unpacking sensor library" },
            { "Проверка драйвера PawnIO", "Checking PawnIO driver" },
            { "Установка драйвера PawnIO", "Installing PawnIO driver" },
            { "Проверка видеодрайвера NVIDIA", "Checking NVIDIA driver" },
            { "Завершение настройки", "Finishing setup" },
            { "Первичная настройка: запуск без прав администратора, часть функций может не работать.", "First-time setup: running without administrator rights, some features may not work." },
            { "Первичная настройка: библиотека датчиков установлена.", "First-time setup: sensor library installed." },
            { "Первичная настройка: не удалось скачать библиотеку датчиков. Температура процессора будет недоступна.", "First-time setup: could not download the sensor library. CPU temperature will be unavailable." },
            { "Первичная настройка: драйвер PawnIO установлен.", "First-time setup: PawnIO driver installed." },
            { "Первичная настройка: драйвер PawnIO не установлен, температура процессора может быть недоступна.", "First-time setup: PawnIO driver is not installed, CPU temperature may be unavailable." },
            { "Первичная настройка завершена.", "First-time setup finished." },
            { "Первичная настройка: ошибка — ", "First-time setup: error — " },
            { "Датчики: библиотека установлена в фоне. Температура процессора появится в ближайшие секунды.", "Sensors: the library was installed in the background. CPU temperature will appear within a few seconds." },
            { "Проверка компонентов", "Checking components" },
            { "Проверка компонентов: докачиваю недостающее.", "Checking components: downloading what is missing." },
            { "Проверка компонентов завершена.", "Component check finished." }
        };

        public static void Set(bool en)
        {
            En = en;
            lock (cache) { cache.Clear(); }
            if (Changed != null) Changed();
        }

        public static string T(string s)
        {
            if (!En || string.IsNullOrEmpty(s)) return s;
            string r;
            if (D.TryGetValue(s, out r)) return r;
            lock (cache)
            {
                if (cache.TryGetValue(s, out r)) return r;
                if (keys == null)
                {
                    List<string> list = new List<string>();
                    foreach (string k in D.Keys) if (k.Length >= 3) list.Add(k);
                    list.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
                    keys = list.ToArray();
                }
                r = s;
                for (int i = 0; i < keys.Length; i++)
                    if (r.IndexOf(keys[i], StringComparison.Ordinal) >= 0) r = r.Replace(keys[i], D[keys[i]]);
                if (cache.Count > 3000) cache.Clear();
                cache[s] = r;
                return r;
            }
        }
    }

    static class LocMsg
    {
        public static DialogResult Show(string text) { return MessageBox.Show(Loc.T(text)); }
        public static DialogResult Show(string text, string caption) { return MessageBox.Show(Loc.T(text), Loc.T(caption)); }
        public static DialogResult Show(string text, string caption, MessageBoxButtons b) { return MessageBox.Show(Loc.T(text), Loc.T(caption), b); }
        public static DialogResult Show(string text, string caption, MessageBoxButtons b, MessageBoxIcon i) { return MessageBox.Show(Loc.T(text), Loc.T(caption), b, i); }
        public static DialogResult Show(IWin32Window owner, string text, string caption, MessageBoxButtons b, MessageBoxIcon i) { return MessageBox.Show(owner, Loc.T(text), Loc.T(caption), b, i); }
    }

    static class Settings
    {
        public static string Lang = "RU";
        public static int ThemeIdx = 0;
        public static string Mon = "111";
        public static string OvMetrics = "11111111111100000";
        public static bool OvBg = true;
        public static bool SetupDone = false;
        public static int SetupTries = 0;
        public static long NgenStamp = 0;
        public static long SetupRepairAt = 0, SetupPawnAt = 0;
        public static int OvPos = 0, OvSize = 1, OvOp = 1;
        public static int OvHotMod = 6, OvHotKey = 0x4F, CloseAction = 0;
        public static int ScrHotMod = 0, ScrHotKey = 0, ScrFmt = 0, QuickHotMod = 0, QuickHotKey = 0, ScrPdfA4 = 0, ScrQ = 0;
        public static int LastPage = 0;
        public static string PsuName = "";
        public static string ScrDir = "", ScrDiscord = "", ScrTgToken = "", ScrTgChat = "";

        public static string ScrFolder()
        {
            if (!string.IsNullOrEmpty(ScrDir)) return ScrDir;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "PCBoost");
        }

        static string FilePath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PCBoost\\settings.txt"); }
        }

        public static void Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    foreach (string line in File.ReadAllLines(FilePath))
                    {
                        int p = line.IndexOf('=');
                        if (p < 0) continue;
                        string k = line.Substring(0, p).Trim().ToLowerInvariant();
                        string v = line.Substring(p + 1).Trim();
                        if (k == "lang") Lang = (v.ToUpperInvariant() == "EN") ? "EN" : "RU";
                        else if (k == "mon")
                        {
                            bool okMon = v.Length == 3;
                            foreach (char ch in v) if (ch != '0' && ch != '1') okMon = false;
                            if (okMon) Mon = v;
                        }
                        else if (k == "ovm")
                        {
                            if (v.Length == 10) v = v + "1100000";
                            else if (v.Length == 15) v = v + "00";
                            bool okOv = v.Length == 17;
                            foreach (char ch2 in v) if (ch2 != '0' && ch2 != '1') okOv = false;
                            if (okOv) OvMetrics = v;
                        }
                        else if (k == "ovbg") { OvBg = v != "0"; }
                        else if (k == "setup") { SetupDone = v == "1"; }
                        else if (k == "closeact") { int ca; if (int.TryParse(v, out ca) && ca >= 0 && ca <= 2) CloseAction = ca; }
                        else if (k == "schk")
                        {
                            string[] sp = v.Split(',');
                            int sm, sk;
                            if (sp.Length == 2 && int.TryParse(sp[0], out sm) && int.TryParse(sp[1], out sk) && sm >= 0 && sm <= 7 && sk >= 0 && sk < 255) { ScrHotMod = sm; ScrHotKey = sk; }
                        }
                        else if (k == "schq")
                        {
                            string[] qp = v.Split(',');
                            int qm, qk;
                            if (qp.Length == 2 && int.TryParse(qp[0], out qm) && int.TryParse(qp[1], out qk) && qm >= 0 && qm <= 7 && qk >= 0 && qk < 255) { QuickHotMod = qm; QuickHotKey = qk; }
                        }
                        else if (k == "scpdf") { ScrPdfA4 = v == "1" ? 1 : 0; }
                        else if (k == "scq") { int qq; if (int.TryParse(v, out qq) && qq >= 0 && qq <= 2) ScrQ = qq; }
                        else if (k == "psu") { PsuName = v; }
                        else if (k == "lastpage") { int lp; if (int.TryParse(v, out lp) && lp >= 0 && lp <= 10) LastPage = lp; }
                        else if (k == "scfmt") { int ff; if (int.TryParse(v, out ff) && ff >= 0 && ff <= 2) ScrFmt = ff; }
                        else if (k == "scdir") { ScrDir = v; }
                        else if (k == "scdc") { ScrDiscord = Dpapi.Unprotect(v); }
                        else if (k == "sctg") { ScrTgToken = Dpapi.Unprotect(v); }
                        else if (k == "sctc") { ScrTgChat = v; }
                        else if (k == "ovhk")
                        {
                            string[] hp = v.Split(',');
                            int hm, hk;
                            if (hp.Length == 2 && int.TryParse(hp[0], out hm) && int.TryParse(hp[1], out hk) && hm >= 0 && hm <= 7 && hk > 0 && hk < 255) { OvHotMod = hm; OvHotKey = hk; }
                        }
                        else if (k == "ngen") { long t7; if (long.TryParse(v, out t7) && t7 >= 0) NgenStamp = t7; }
                        else if (k == "setuppawn") { long t6; if (long.TryParse(v, out t6) && t6 >= 0) SetupPawnAt = t6; }
                        else if (k == "setuprepair") { long t5; if (long.TryParse(v, out t5) && t5 >= 0) SetupRepairAt = t5; }
                        else if (k == "setuptries") { int t4; if (int.TryParse(v, out t4) && t4 >= 0) SetupTries = t4; }
                        else if (k == "ovpos") { int t1; if (int.TryParse(v, out t1) && t1 >= 0 && t1 <= 3) OvPos = t1; }
                        else if (k == "ovsize") { int t2; if (int.TryParse(v, out t2) && t2 >= 0 && t2 <= 2) OvSize = t2; }
                        else if (k == "ovop") { int t3; if (int.TryParse(v, out t3) && t3 >= 0 && t3 <= 2) OvOp = t3; }
                        else if (k == "theme")
                        {
                            int t;
                            if (int.TryParse(v, out t) && t >= 0 && t <= 2) ThemeIdx = t;
                        }
                    }
            }
            catch { }
            Loc.En = (Lang == "EN");
            Theme.Cur = ThemeIdx;
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, "lang=" + Lang + "\r\ntheme=" + ThemeIdx.ToString() + "\r\nmon=" + Mon + "\r\novm=" + OvMetrics + "\r\novpos=" + OvPos.ToString() + "\r\novsize=" + OvSize.ToString() + "\r\novop=" + OvOp.ToString() + "\r\novbg=" + (OvBg ? "1" : "0") + "\r\nsetup=" + (SetupDone ? "1" : "0") + "\r\nsetuptries=" + SetupTries.ToString() + "\r\nsetuprepair=" + SetupRepairAt.ToString() + "\r\nsetuppawn=" + SetupPawnAt.ToString() + "\r\nngen=" + NgenStamp.ToString() + "\r\novhk=" + OvHotMod.ToString() + "," + OvHotKey.ToString() + "\r\ncloseact=" + CloseAction.ToString() + "\r\nschk=" + ScrHotMod.ToString() + "," + ScrHotKey.ToString() + "\r\nschq=" + QuickHotMod.ToString() + "," + QuickHotKey.ToString() + "\r\nscpdf=" + ScrPdfA4.ToString() + "\r\nscq=" + ScrQ.ToString() + "\r\npsu=" + (PsuName ?? "").Replace("\r", "").Replace("\n", "") + "\r\nlastpage=" + LastPage.ToString() + "\r\nscfmt=" + ScrFmt.ToString() + "\r\nscdir=" + ScrDir + "\r\nscdc=" + Dpapi.Protect(ScrDiscord) + "\r\nsctg=" + Dpapi.Protect(ScrTgToken) + "\r\nsctc=" + ScrTgChat + "\r\n");
            }
            catch { }
        }
    }

    static class Dpapi
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Blob { public int cb; public IntPtr pb; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptProtectData(ref Blob i, string d, IntPtr e, IntPtr r, IntPtr p, int f, out Blob o);
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptUnprotectData(ref Blob i, IntPtr d, IntPtr e, IntPtr r, IntPtr p, int f, out Blob o);
        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr h);

        static byte[] Run(byte[] data, bool enc)
        {
            Blob bi = new Blob();
            Blob bo;
            bi.cb = data.Length;
            bi.pb = Marshal.AllocHGlobal(data.Length);
            try
            {
                Marshal.Copy(data, 0, bi.pb, data.Length);
                bool ok;
                if (enc) ok = CryptProtectData(ref bi, "PCBoost", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out bo);
                else ok = CryptUnprotectData(ref bi, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out bo);
                if (!ok) throw new Exception("dpapi");
                byte[] res = new byte[bo.cb];
                Marshal.Copy(bo.pb, res, 0, bo.cb);
                LocalFree(bo.pb);
                return res;
            }
            finally { Marshal.FreeHGlobal(bi.pb); }
        }

        public static string Protect(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            try { return Convert.ToBase64String(Run(System.Text.Encoding.UTF8.GetBytes(s), true)); }
            catch { return ""; }
        }

        public static string Unprotect(string b64)
        {
            if (string.IsNullOrEmpty(b64)) return "";
            try { return System.Text.Encoding.UTF8.GetString(Run(Convert.FromBase64String(b64), false)); }
            catch { return ""; }
        }
    }

    static class ShotSend
    {
        static string Post(string url, string[][] fields, string fileField, string fileName, byte[] data, string mime)
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | ServicePointManager.SecurityProtocol; } catch { }
            string boundary = "----pcboost" + Guid.NewGuid().ToString("N");
            System.Text.Encoding enc = new System.Text.UTF8Encoding(false);
            MemoryStream ms = new MemoryStream();
            foreach (string[] f in fields)
            {
                byte[] hb = enc.GetBytes("--" + boundary + "\r\nContent-Disposition: form-data; name=\"" + f[0] + "\"\r\n\r\n" + f[1] + "\r\n");
                ms.Write(hb, 0, hb.Length);
            }
            byte[] fh = enc.GetBytes("--" + boundary + "\r\nContent-Disposition: form-data; name=\"" + fileField + "\"; filename=\"" + fileName + "\"\r\nContent-Type: " + mime + "\r\n\r\n");
            ms.Write(fh, 0, fh.Length);
            ms.Write(data, 0, data.Length);
            byte[] tail = enc.GetBytes("\r\n--" + boundary + "--\r\n");
            ms.Write(tail, 0, tail.Length);
            byte[] body = ms.ToArray();

            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "multipart/form-data; boundary=" + boundary;
            req.ContentLength = body.Length;
            req.Timeout = 60000;
            req.UserAgent = "PCBoost";
            try
            {
                using (Stream rs = req.GetRequestStream()) rs.Write(body, 0, body.Length);
                using (WebResponse resp = req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream()))
                    return sr.ReadToEnd();
            }
            catch (WebException ex)
            {
                string txt = "";
                try
                {
                    if (ex.Response != null)
                        using (StreamReader sr2 = new StreamReader(ex.Response.GetResponseStream())) txt = sr2.ReadToEnd();
                }
                catch { }
                if (txt.Length > 300) txt = txt.Substring(0, 300);
                throw new Exception(ex.Status == WebExceptionStatus.ProtocolError ? txt : ex.Message);
            }
        }

        public static void ToDiscord(string hook, byte[] data, string name, string mime)
        {
            if (string.IsNullOrEmpty(hook) || !hook.StartsWith("https://")) throw new Exception("Webhook URL");
            Post(hook, new string[0][], "files[0]", name, data, mime);
        }

        public static void ToTelegram(string token, string chat, byte[] data, string name, string mime, bool asDoc)
        {
            string url = "https://api.telegram.org/bot" + token.Trim() + "/" + (asDoc ? "sendDocument" : "sendPhoto");
            Post(url, new string[][] { new string[] { "chat_id", chat.Trim() } }, asDoc ? "document" : "photo", name, data, mime);
        }
    }

    class ShotAnn
    {
        public int Kind;
        public List<Point> Pts = new List<Point>();
        public Color Col;
        public int W = 4;
        public string Text = "";

        static StringFormat Fmt()
        {
            StringFormat sf = new StringFormat(StringFormat.GenericTypographic);
            sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
            return sf;
        }

        public static void DrawText(Graphics g, string text, Point at, int boxH, Color c)
        {
            if (string.IsNullOrEmpty(text)) return;
            using (Font f = new Font(UI.FontName, TextPx(boxH), FontStyle.Bold, GraphicsUnit.Pixel))
            using (SolidBrush b = new SolidBrush(c))
            using (StringFormat sf = Fmt())
                g.DrawString(text, f, b, at.X + 2, at.Y + 1, sf);
        }

        public static float TextWidth(Graphics g, string text, int boxH)
        {
            if (string.IsNullOrEmpty(text)) return 0f;
            using (Font f = new Font(UI.FontName, TextPx(boxH), FontStyle.Bold, GraphicsUnit.Pixel))
            using (StringFormat sf = Fmt())
                return g.MeasureString(text, f, PointF.Empty, sf).Width;
        }

        public static float TextPx(int boxHeight)
        {
            return Math.Max(10f, Math.Min(240f, boxHeight * 0.62f));
        }

        public static Rectangle Norm(Point a, Point b)
        {
            return Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
        }

        public static void Draw(Graphics g, Bitmap img, ShotAnn a)
        {
            if (a.Pts.Count == 0) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (a.Kind == 0 || a.Kind == 1)
            {
                float pw = a.Kind == 1 ? a.W * 4 : a.W;
                Color c = a.Kind == 1 ? Color.FromArgb(110, a.Col) : a.Col;
                if (a.Pts.Count == 1)
                {
                    using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, a.Pts[0].X - pw / 2, a.Pts[0].Y - pw / 2, pw, pw);
                    return;
                }
                using (Pen pen = new Pen(c, pw))
                {
                    pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                    g.DrawLines(pen, a.Pts.ToArray());
                }
            }
            else if (a.Kind == 2 && a.Pts.Count > 1)
            {
                using (Pen pen = new Pen(a.Col, a.W))
                {
                    pen.CustomEndCap = new AdjustableArrowCap(3f, 3f, true);
                    pen.StartCap = LineCap.Round;
                    g.DrawLine(pen, a.Pts[0], a.Pts[1]);
                }
            }
            else if (a.Kind == 3 && a.Pts.Count > 1)
            {
                Rectangle r = Norm(a.Pts[0], a.Pts[1]);
                using (Pen pen = new Pen(a.Col, a.W))
                {
                    pen.LineJoin = LineJoin.Round;
                    g.DrawRectangle(pen, r);
                }
            }
            else if (a.Kind == 4)
            {
                int bh = a.Pts.Count > 1 ? Math.Abs(a.Pts[1].Y - a.Pts[0].Y) : (int)((14 + a.W * 3) / 0.62f);
                DrawText(g, a.Text, a.Pts[0], bh, a.Col);
            }
            else if (a.Kind == 5 && a.Pts.Count > 1)
            {
                Rectangle r = Rectangle.Intersect(Norm(a.Pts[0], a.Pts[1]), new Rectangle(0, 0, img.Width, img.Height));
                if (r.Width < 2 || r.Height < 2) return;
                int bw = Math.Max(1, r.Width / 12), bh = Math.Max(1, r.Height / 12);
                using (Bitmap t = new Bitmap(bw, bh))
                {
                    using (Graphics tg = Graphics.FromImage(t))
                    {
                        tg.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        tg.DrawImage(img, new Rectangle(0, 0, bw, bh), r, GraphicsUnit.Pixel);
                    }
                    InterpolationMode im = g.InterpolationMode;
                    PixelOffsetMode po = g.PixelOffsetMode;
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(t, r);
                    g.InterpolationMode = im;
                    g.PixelOffsetMode = po;
                }
            }
        }
    }

    static class ShotOps
    {
        public static string Ask(Form owner, string title)
        {
            using (Form f = new Form())
            {
                f.Text = Loc.T(title);
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterParent;
                f.MaximizeBox = false; f.MinimizeBox = false; f.ShowInTaskbar = false;
                f.ClientSize = new Size(UI.D(380), UI.D(110));
                TextBox tb = new TextBox();
                tb.Left = UI.D(14); tb.Top = UI.D(16); tb.Width = UI.D(352);
                tb.Font = UI.F(10f, FontStyle.Regular);
                Button ok = new Button();
                ok.Text = Loc.T("ОК"); ok.DialogResult = DialogResult.OK;
                ok.Left = UI.D(190); ok.Top = UI.D(62); ok.Width = UI.D(80); ok.Height = UI.D(30);
                Button cn = new Button();
                cn.Text = Loc.T("Отмена"); cn.DialogResult = DialogResult.Cancel;
                cn.Left = UI.D(282); cn.Top = UI.D(62); cn.Width = UI.D(84); cn.Height = UI.D(30);
                f.Controls.Add(tb); f.Controls.Add(ok); f.Controls.Add(cn);
                f.AcceptButton = ok; f.CancelButton = cn;
                return f.ShowDialog(owner) == DialogResult.OK ? tb.Text : null;
            }
        }

        public static byte[] Encode(Bitmap b, bool jpg)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                if (!jpg) b.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                else
                {
                    System.Drawing.Imaging.ImageCodecInfo codec = null;
                    foreach (System.Drawing.Imaging.ImageCodecInfo c in System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders())
                        if (c.MimeType == "image/jpeg") codec = c;
                    System.Drawing.Imaging.EncoderParameters ep = new System.Drawing.Imaging.EncoderParameters(1);
                    ep.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, Settings.ScrQ == 1 ? 80L : (Settings.ScrQ == 2 ? 65L : 92L));
                    b.Save(ms, codec, ep);
                }
                return ms.ToArray();
            }
        }

        public static string ExtOf(int fmt) { return fmt == 1 ? ".jpg" : (fmt == 2 ? ".pdf" : ".png"); }

        public static byte[] EncodeFmt(Bitmap b, int fmt)
        {
            if (fmt == 2) return Pdf(b);
            return Encode(b, fmt == 1);
        }

        public static byte[] Pdf(Bitmap b)
        {
            byte[] jpg = Encode(b, true);
            System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
            float pwf = b.Width * 0.75f, phf = b.Height * 0.75f;
            float iw = pwf, ih = phf, ix = 0f, iy = 0f;
            if (Settings.ScrPdfA4 == 1)
            {
                pwf = 595.28f; phf = 841.89f;
                if (b.Width > b.Height) { float tmp = pwf; pwf = phf; phf = tmp; }
                float m = 28f;
                float k = Math.Min((pwf - 2 * m) / b.Width, (phf - 2 * m) / b.Height);
                if (k > 0.75f) k = 0.75f;
                iw = b.Width * k; ih = b.Height * k;
                ix = (pwf - iw) / 2f; iy = (phf - ih) / 2f;
            }
            string pw = pwf.ToString("0.##", ci), ph = phf.ToString("0.##", ci);
            System.Text.Encoding en = System.Text.Encoding.ASCII;
            MemoryStream ms = new MemoryStream();
            List<int> offs = new List<int>();
            byte[] head = en.GetBytes("%PDF-1.4\n");
            ms.Write(head, 0, head.Length);
            byte[] bin = new byte[] { 0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A };
            ms.Write(bin, 0, bin.Length);
            string content = "q " + iw.ToString("0.##", ci) + " 0 0 " + ih.ToString("0.##", ci) + " " + ix.ToString("0.##", ci) + " " + iy.ToString("0.##", ci) + " cm /Im0 Do Q";
            string[] objs = new string[] {
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 " + pw + " " + ph + "] /Resources << /XObject << /Im0 4 0 R >> >> /Contents 5 0 R >>" };
            for (int i = 0; i < objs.Length; i++)
            {
                offs.Add((int)ms.Position);
                byte[] ob = en.GetBytes((i + 1).ToString() + " 0 obj\n" + objs[i] + "\nendobj\n");
                ms.Write(ob, 0, ob.Length);
            }
            offs.Add((int)ms.Position);
            byte[] h4 = en.GetBytes("4 0 obj\n<< /Type /XObject /Subtype /Image /Width " + b.Width.ToString() + " /Height " + b.Height.ToString() + " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length " + jpg.Length.ToString() + " >>\nstream\n");
            ms.Write(h4, 0, h4.Length);
            ms.Write(jpg, 0, jpg.Length);
            byte[] t4 = en.GetBytes("\nendstream\nendobj\n");
            ms.Write(t4, 0, t4.Length);
            offs.Add((int)ms.Position);
            byte[] o5 = en.GetBytes("5 0 obj\n<< /Length " + content.Length.ToString() + " >>\nstream\n" + content + "\nendstream\nendobj\n");
            ms.Write(o5, 0, o5.Length);
            int xref = (int)ms.Position;
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append("xref\n0 6\n0000000000 65535 f \n");
            foreach (int o in offs) sb.Append(o.ToString("0000000000", ci)).Append(" 00000 n \n");
            sb.Append("trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n").Append(xref.ToString()).Append("\n%%EOF\n");
            byte[] tr = en.GetBytes(sb.ToString());
            ms.Write(tr, 0, tr.Length);
            return ms.ToArray();
        }

        public static string UniquePath()
        {
            string dir = Settings.ScrFolder();
            Directory.CreateDirectory(dir);
            string ext = ExtOf(Settings.ScrFmt);
            string baseName = Path.Combine(dir, "Screenshot_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            string path = baseName + ext;
            int n = 1;
            while (File.Exists(path)) { path = baseName + "_" + n.ToString() + ext; n++; }
            return path;
        }

        public static string Save(Form owner, Bitmap f)
        {
            using (SaveFileDialog d = new SaveFileDialog())
            {
                string dir = Settings.ScrFolder();
                try { Directory.CreateDirectory(dir); } catch { }
                d.Filter = "PNG|*.png|JPEG|*.jpg|PDF|*.pdf";
                d.FilterIndex = Settings.ScrFmt + 1;
                d.InitialDirectory = dir;
                d.FileName = "Screenshot_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                d.AddExtension = true;
                d.DefaultExt = "png";
                if (d.ShowDialog(owner) != DialogResult.OK) return null;
                string low = d.FileName.ToLowerInvariant();
                File.WriteAllBytes(d.FileName, EncodeFmt(f, low.EndsWith(".pdf") ? 2 : ((low.EndsWith(".jpg") || low.EndsWith(".jpeg")) ? 1 : 0)));
                return d.FileName;
            }
        }

        public static void Print(Form owner, Bitmap f)
        {
            using (System.Drawing.Printing.PrintDocument doc = new System.Drawing.Printing.PrintDocument())
            using (PrintDialog dlg = new PrintDialog())
            {
                doc.DocumentName = "Screenshot";
                doc.DefaultPageSettings.Landscape = f.Width > f.Height;
                doc.PrintPage += delegate(object o, System.Drawing.Printing.PrintPageEventArgs e) {
                    Rectangle m = e.MarginBounds;
                    float k = Math.Min((float)m.Width / f.Width, (float)m.Height / f.Height);
                    if (k > 1f) k = 1f;
                    int w = (int)(f.Width * k), h = (int)(f.Height * k);
                    e.Graphics.DrawImage(f, m.Left + (m.Width - w) / 2, m.Top, w, h);
                    e.HasMorePages = false;
                };
                dlg.Document = doc;
                if (dlg.ShowDialog(owner) == DialogResult.OK) doc.Print();
            }
        }

        public static string SendAsync(bool tg, Bitmap f, Action<string> done)
        {
            string hook = Settings.ScrDiscord, tok = Settings.ScrTgToken, chat = Settings.ScrTgChat;
            if (tg && (string.IsNullOrEmpty(tok) || string.IsNullOrEmpty(chat)))
                return Loc.T("Укажите токен и ID чата Telegram во вкладке «Скриншот».");
            if (!tg && string.IsNullOrEmpty(hook))
                return Loc.T("Укажите вебхук Discord во вкладке «Скриншот».");
            bool jpg = false, asDoc = false;
            int limit = tg ? 9500000 : 19000000;
            byte[] data = Encode(f, false);
            if (data.Length > limit) { data = Encode(f, true); jpg = true; }
            if (tg && (f.Width + f.Height > 10000 || f.Width > f.Height * 20 || f.Height > f.Width * 20)) asDoc = true;
            string name = "screenshot" + (jpg ? ".jpg" : ".png");
            string mime = jpg ? "image/jpeg" : "image/png";
            ThreadPool.QueueUserWorkItem(delegate {
                string err = null;
                try
                {
                    if (tg) ShotSend.ToTelegram(tok, chat, data, name, mime, asDoc);
                    else ShotSend.ToDiscord(hook, data, name, mime);
                }
                catch (Exception ex) { err = ex.Message; }
                done(err);
            });
            return null;
        }
    }

    class SnipForm : Form
    {
        Bitmap bmp, dim;
        Rectangle vs, sel, bounds;
        bool hasSel;
        int mode, hnd;
        Point pDown;
        Rectangle selDown;
        int tool = -1, wi = 1;
        Color col = Color.FromArgb(255, 229, 72, 77);
        List<ShotAnn> items = new List<ShotAnn>();
        ShotAnn cur;
        List<Control> toolCtl = new List<Control>(), actCtl = new List<Control>();
        Point[] toolOff, actOff;
        Size toolSize, actSize;
        ShotAnn dragAnn;
        Point annD0, annD1;
        bool editing, caretOn;
        string edText = "";
        int edCaret;
        Rectangle edRect;
        System.Windows.Forms.Timer caretTimer;
        Color edCol;
        Rectangle textRect;
        GradButton[] toolBtns, colBtns;
        GradButton btnW, bTg, bDc;
        Label status;
        public string ResultMsg = "", ResultPath = "";
        static readonly string[] ToolNames = { "Перо", "Маркер", "Стрелка", "Рамка", "Текст", "Размытие" };
        static readonly int[] Widths = { 2, 4, 7, 12 };
        static readonly Color[] Pal = {
            Color.FromArgb(255, 229, 72, 77), Color.FromArgb(255, 245, 197, 66), Color.FromArgb(255, 63, 185, 80),
            Color.FromArgb(255, 79, 140, 255), Color.FromArgb(255, 255, 255, 255), Color.FromArgb(255, 20, 20, 20) };

        static void Style(GradButton b, bool on)
        {
            if (on) { b.C1 = Theme.C(12); b.C2 = Theme.C(13); b.ForeColor = Theme.C(14); b.Outline = Color.Empty; }
            else { b.C1 = Theme.C(15); b.C2 = Theme.C(16); b.ForeColor = Theme.C(8); b.Outline = Theme.C(17); }
        }

        ToolTip tt = new ToolTip();

        GradButton Mk(int icon, string tip, int w, int h)
        {
            GradButton b = new GradButton();
            b.Icon = icon;
            b.Width = UI.D(w);
            b.Height = UI.D(h);
            b.Font = UI.F(9.5f, FontStyle.Bold);
            b.Margin = new Padding(UI.D(2));
            b.NoFocus();
            b.MouseDown += delegate { CloseEditor(true); };
            b.Pill = true;
            Style(b, false);
            tt.SetToolTip(b, Loc.T(tip));
            return b;
        }

        public SnipForm(Bitmap b, Rectangle virtualScreen)
        {
            bmp = b; vs = virtualScreen;
            bounds = new Rectangle(0, 0, b.Width, b.Height);
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = vs;
            TopMost = true;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            Cursor = Cursors.Cross;
            KeyPreview = true;
            BackColor = Color.Black;
            dim = new Bitmap(b.Width, b.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(dim))
            {
                g.DrawImageUnscaled(b, 0, 0);
                using (SolidBrush br = new SolidBrush(Color.FromArgb(130, 0, 0, 0))) g.FillRectangle(br, 0, 0, b.Width, b.Height);
            }
            BuildBars();
            Shown += delegate { Bounds = vs; Activate(); };
        }

        void BuildBars()
        {
            toolBtns = new GradButton[ToolNames.Length];
            for (int i = 0; i < ToolNames.Length; i++)
            {
                int ti = i;
                GradButton b = Mk(i + 1, ToolNames[i], 36, 32);
                b.Click += delegate { tool = (tool == ti) ? -1 : ti; RefreshTools(); };
                toolBtns[i] = b;
                toolCtl.Add(b);
            }
            btnW = Mk(8, "Толщина: ", 36, 32);
            btnW.Click += delegate { wi = (wi + 1) % Widths.Length; RefreshTools(); };
            toolCtl.Add(btnW);
            GradButton bUndo = Mk(7, "Отменить", 36, 32);
            bUndo.Click += delegate { Undo(); };
            toolCtl.Add(bUndo);
            colBtns = new GradButton[Pal.Length];
            for (int i = 0; i < Pal.Length; i++)
            {
                int ci = i;
                GradButton b = Mk(0, "", 36, 20);
                b.C1 = Pal[i]; b.C2 = Pal[i];
                b.Click += delegate { col = Pal[ci]; RefreshTools(); };
                colBtns[i] = b;
                toolCtl.Add(b);
            }

            bTg = Mk(9, "Telegram", 40, 32);
            bDc = Mk(10, "Discord", 40, 32);
            GradButton bPrint = Mk(11, "Печать", 40, 32);
            GradButton bCopy = Mk(12, "Копировать", 40, 32);
            GradButton bSave = Mk(13, "Сохранить", 40, 32);
            GradButton bClose = Mk(14, "Закрыть", 40, 32);
            Color tgc = Color.FromArgb(255, 42, 171, 238), dcc = Color.FromArgb(255, 88, 101, 242);
            bTg.C1 = tgc; bTg.C2 = tgc; bTg.ForeColor = Color.White; bTg.Outline = Color.Empty;
            bDc.C1 = dcc; bDc.C2 = dcc; bDc.ForeColor = Color.White; bDc.Outline = Color.Empty;
            bTg.Click += delegate { DoSend(true); };
            bDc.Click += delegate { DoSend(false); };
            bPrint.Click += delegate { DoPrint(); };
            bCopy.Click += delegate { DoCopy(); };
            bSave.Click += delegate { DoSave(); };
            bClose.Click += delegate { DialogResult = DialogResult.Cancel; };
            Style(bSave, true);
            actCtl.Add(bTg); actCtl.Add(bDc); actCtl.Add(bPrint);
            actCtl.Add(bCopy); actCtl.Add(bSave); actCtl.Add(bClose);

            status = new Label();
            status.AutoSize = true;
            status.MaximumSize = new Size(UI.D(320), 0);
            status.Font = UI.F(9.5f, FontStyle.Regular);
            status.ForeColor = Theme.C(9);
            status.BackColor = Color.Transparent;
            status.Visible = false;
            Controls.Add(status);

            int gap = UI.D(4);
            toolOff = new Point[toolCtl.Count];
            int iconCount = ToolNames.Length + 2;
            int y = 0, maxX = 0;
            for (int i = 0; i < toolCtl.Count; i++)
            {
                Control c = toolCtl[i];
                int rel = i < iconCount ? i : i - iconCount;
                int col2 = rel % 2;
                if (i == iconCount) y = ((iconCount + 1) / 2) * (UI.D(32) + gap);
                int row = rel / 2;
                int rowH = i < iconCount ? UI.D(32) : UI.D(20);
                int yy = i < iconCount ? row * (UI.D(32) + gap) : y + row * (UI.D(20) + gap);
                toolOff[i] = new Point(col2 * (UI.D(36) + gap), yy);
                maxX = Math.Max(maxX, toolOff[i].X + c.Width);
                toolSize = new Size(maxX, Math.Max(toolSize.Height, yy + rowH));
                Controls.Add(c);
                c.Visible = false;
            }
            actOff = new Point[actCtl.Count];
            int ax = 0;
            for (int i = 0; i < actCtl.Count; i++)
            {
                actOff[i] = new Point(ax, 0);
                ax += actCtl[i].Width + gap;
                Controls.Add(actCtl[i]);
                actCtl[i].Visible = false;
            }
            actSize = new Size(ax - gap, UI.D(32));
            RefreshTools();
        }

        void RefreshTools()
        {
            for (int i = 0; i < toolBtns.Length; i++) Style(toolBtns[i], i == tool);
            for (int i = 0; i < colBtns.Length; i++)
            {
                bool on = colBtns[i].C1.ToArgb() == col.ToArgb();
                colBtns[i].Outline = on ? Theme.C(11) : Color.Empty;
                Color p = Pal[i];
                colBtns[i].ForeColor = (p.R * 3 + p.G * 6 + p.B) / 10 > 140 ? Color.Black : Color.White;
                colBtns[i].Text = on ? "✓" : "";
            }
            tt.SetToolTip(btnW, Loc.T("Толщина: ") + Widths[wi].ToString());
            Invalidate(sel);
        }

        void SetStatus(string t, bool ok)
        {
            status.Text = t;
            status.ForeColor = ok ? Theme.C(32) : Theme.C(30);
            PlaceBars();
        }

        Rectangle Outer(Rectangle r)
        {
            Rectangle o = r;
            o.Inflate(UI.D(10), UI.D(10));
            Rectangle lab = new Rectangle(r.Left - 4, r.Top - UI.D(34), UI.D(170), UI.D(64));
            return Rectangle.Union(o, lab);
        }

        void HideBars()
        {
            foreach (Control c in toolCtl) c.Visible = false;
            foreach (Control c in actCtl) c.Visible = false;
            status.Visible = false;
        }

        void PlaceBars()
        {
            if (!hasSel) { HideBars(); return; }
            int gap = UI.D(6);
            int ax = Math.Max(0, Math.Min(Width - actSize.Width, sel.Right - actSize.Width));
            int ay = sel.Bottom + gap;
            if (ay + actSize.Height > Height) ay = sel.Top - actSize.Height - gap;
            if (ay < 0) ay = Math.Max(0, sel.Bottom - actSize.Height - gap);
            int tx = sel.Right + gap;
            if (tx + toolSize.Width > Width) tx = sel.Left - toolSize.Width - gap;
            if (tx < 0) tx = Math.Max(0, sel.Right - toolSize.Width - gap);
            int ty = Math.Max(0, Math.Min(Height - toolSize.Height, sel.Top));
            SuspendLayout();
            for (int i = 0; i < toolCtl.Count; i++)
            {
                toolCtl[i].Location = new Point(tx + toolOff[i].X, ty + toolOff[i].Y);
                toolCtl[i].Visible = true;
            }
            for (int i = 0; i < actCtl.Count; i++)
            {
                actCtl[i].Location = new Point(ax + actOff[i].X, ay + actOff[i].Y);
                actCtl[i].Visible = true;
            }
            if (status.Text.Length > 0)
            {
                int sy = ay + actSize.Height + UI.D(3);
                if (sy + status.Height > Height) sy = ay - status.Height - UI.D(3);
                status.Location = new Point(ax, Math.Max(0, sy));
                status.Visible = true;
                status.BringToFront();
            }
            else status.Visible = false;
            ResumeLayout(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && dim != null) { dim.Dispose(); dim = null; }
            if (disposing) { tt.Dispose(); if (caretTimer != null) caretTimer.Dispose(); }
            base.Dispose(disposing);
        }

        Point HP(int i, Rectangle r)
        {
            int cx = (r.Left + r.Right) / 2, cy = (r.Top + r.Bottom) / 2;
            switch (i)
            {
                case 0: return new Point(r.Left, r.Top);
                case 1: return new Point(cx, r.Top);
                case 2: return new Point(r.Right, r.Top);
                case 3: return new Point(r.Right, cy);
                case 4: return new Point(r.Right, r.Bottom);
                case 5: return new Point(cx, r.Bottom);
                case 6: return new Point(r.Left, r.Bottom);
                default: return new Point(r.Left, cy);
            }
        }

        int HitHandle(Point p)
        {
            if (!hasSel) return -1;
            int t = UI.D(7);
            for (int i = 0; i < 8; i++)
            {
                Point h = HP(i, sel);
                if (Math.Abs(p.X - h.X) <= t && Math.Abs(p.Y - h.Y) <= t) return i;
            }
            return -1;
        }

        void ResetSel()
        {
            hasSel = false;
            sel = Rectangle.Empty;
            items.Clear();
            cur = null;
            tool = -1;
            RefreshTools();
            PlaceBars();
            Invalidate();
        }

        void Undo()
        {
            if (items.Count > 0) { items.RemoveAt(items.Count - 1); Invalidate(sel); }
        }

        Bitmap Result()
        {
            CloseEditor(true);
            Bitmap r = new Bitmap(sel.Width, sel.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(r))
            {
                g.DrawImage(bmp, 0, 0, sel, GraphicsUnit.Pixel);
                g.TranslateTransform(-sel.X, -sel.Y);
                foreach (ShotAnn a in items) ShotAnn.Draw(g, bmp, a);
            }
            return r;
        }

        void Finish(string msg)
        {
            ResultMsg = msg;
            DialogResult = DialogResult.OK;
        }

        void DoSave()
        {
            try
            {
                using (Bitmap r = Result())
                {
                    string path = ShotOps.Save(this, r);
                    if (path != null) { ResultPath = path; Finish(Loc.T("Сохранено: ") + path); }
                }
            }
            catch (Exception ex) { SetStatus(Loc.T("Не удалось сохранить: ") + ex.Message, false); }
        }

        void DoCopy()
        {
            try
            {
                using (Bitmap r = Result()) Clipboard.SetImage(r);
                Finish(Loc.T("Скриншот скопирован в буфер."));
            }
            catch (Exception ex) { SetStatus(ex.Message, false); }
        }

        void DoPrint()
        {
            try
            {
                using (Bitmap r = Result()) ShotOps.Print(this, r);
                Finish("");
            }
            catch (Exception ex) { SetStatus(ex.Message, false); }
        }

        void DoSend(bool tg)
        {
            string err;
            try
            {
                using (Bitmap r = Result())
                    err = ShotOps.SendAsync(tg, r, delegate(string e2) {
                        try
                        {
                            BeginInvoke(new MethodInvoker(delegate {
                                bTg.Enabled = true; bDc.Enabled = true;
                                if (e2 == null) Finish(Loc.T("Отправлено."));
                                else SetStatus(Loc.T("Ошибка отправки: ") + e2, false);
                            }));
                        }
                        catch { }
                    });
            }
            catch (Exception ex) { err = ex.Message; }
            if (err != null) { SetStatus(err, false); return; }
            bTg.Enabled = false; bDc.Enabled = false;
            SetStatus(Loc.T("Отправляю…"), true);
        }

        void OpenEditor(Rectangle r)
        {
            CloseEditor(false);
            r = Rectangle.Intersect(r, sel);
            if (r.Width < UI.D(40)) r.Width = Math.Max(UI.D(40), Math.Min(UI.D(160), sel.Right - r.X));
            if (r.Height < UI.D(14)) r.Height = UI.D(14);
            edRect = r;
            edCol = col;
            edText = "";
            edCaret = 0;
            editing = true;
            caretOn = true;
            if (caretTimer == null)
            {
                caretTimer = new System.Windows.Forms.Timer();
                caretTimer.Interval = 530;
                caretTimer.Tick += delegate {
                    if (!editing) return;
                    caretOn = !caretOn;
                    Rectangle ir = edRect;
                    ir.Inflate(UI.D(8), UI.D(8));
                    Invalidate(ir);
                };
            }
            caretTimer.Start();
            ActiveControl = null;
            Focus();
            Invalidate(sel);
        }

        void EditChanged()
        {
            using (Graphics mg = CreateGraphics())
            {
                int w = (int)ShotAnn.TextWidth(mg, edText, edRect.Height) + UI.D(18);
                int minW = Math.Max(UI.D(40), edRect.Width);
                edRect.Width = Math.Max(minW, Math.Min(w, sel.Right - edRect.X));
            }
            caretOn = true;
            Invalidate(sel);
        }

        void CloseEditor(bool commit)
        {
            if (!editing) return;
            editing = false;
            if (caretTimer != null) caretTimer.Stop();
            if (commit && edText.Trim().Length > 0)
            {
                ShotAnn ta = new ShotAnn();
                ta.Kind = 4; ta.Text = edText; ta.Col = edCol; ta.W = Widths[wi];
                ta.Pts.Add(edRect.Location);
                ta.Pts.Add(new Point(edRect.Right, edRect.Bottom));
                items.Add(ta);
            }
            edText = "";
            Invalidate(sel);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (editing)
            {
                Keys k = keyData & Keys.KeyCode;
                bool ctrl = (keyData & Keys.Control) != 0;
                if (k == Keys.Enter) { CloseEditor(true); return true; }
                if (k == Keys.Escape) { CloseEditor(false); return true; }
                if (k == Keys.Back) { if (edCaret > 0) { edText = edText.Remove(edCaret - 1, 1); edCaret--; EditChanged(); } return true; }
                if (k == Keys.Delete) { if (edCaret < edText.Length) { edText = edText.Remove(edCaret, 1); EditChanged(); } return true; }
                if (k == Keys.Left) { if (edCaret > 0) edCaret--; caretOn = true; Invalidate(sel); return true; }
                if (k == Keys.Right) { if (edCaret < edText.Length) edCaret++; caretOn = true; Invalidate(sel); return true; }
                if (k == Keys.Home) { edCaret = 0; caretOn = true; Invalidate(sel); return true; }
                if (k == Keys.End) { edCaret = edText.Length; caretOn = true; Invalidate(sel); return true; }
                if (ctrl)
                {
                    if (k == Keys.V && Clipboard.ContainsText())
                    {
                        string t = Clipboard.GetText().Replace("\r", "").Replace("\n", " ");
                        edText = edText.Insert(edCaret, t);
                        edCaret += t.Length;
                        EditChanged();
                    }
                    return true;
                }
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (!editing) return;
            e.Handled = true;
            if (char.IsControl(e.KeyChar)) return;
            edText = edText.Insert(edCaret, e.KeyChar.ToString());
            edCaret++;
            EditChanged();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (editing) return;
            if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; return; }
            if (!hasSel || !e.Control) return;
            if (e.KeyCode == Keys.Z) Undo();
            else if (e.KeyCode == Keys.C) DoCopy();
            else if (e.KeyCode == Keys.S) DoSave();
            else if (e.KeyCode == Keys.P) DoPrint();
        }

        ShotAnn HitText(Point p)
        {
            for (int i = items.Count - 1; i >= 0; i--)
            {
                ShotAnn a = items[i];
                if (a.Kind != 4 || a.Pts.Count < 2) continue;
                Rectangle r = ShotAnn.Norm(a.Pts[0], a.Pts[1]);
                r.Inflate(UI.D(4), UI.D(4));
                if (r.Contains(p)) return a;
            }
            return null;
        }

        void StartDraw(Point p)
        {
            if (tool == 4)
            {
                mode = 5;
                textRect = new Rectangle(p, Size.Empty);
                return;
            }
            cur = new ShotAnn();
            cur.Kind = tool; cur.Col = col; cur.W = Widths[wi];
            cur.Pts.Add(p);
            if (tool >= 2) cur.Pts.Add(p);
            mode = 4;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right)
            {
                if (hasSel) ResetSel(); else DialogResult = DialogResult.Cancel;
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            CloseEditor(true);
            Point p = e.Location;
            pDown = p; selDown = sel;
            if (hasSel)
            {
                int h = HitHandle(p);
                if (h >= 0) { mode = 3; hnd = h; HideBars(); return; }
                if (sel.Contains(p) && (tool < 0 || tool == 4))
                {
                    ShotAnn ta = HitText(p);
                    if (ta != null)
                    {
                        dragAnn = ta; annD0 = ta.Pts[0]; annD1 = ta.Pts[1];
                        mode = 6;
                        return;
                    }
                }
                if (sel.Contains(p))
                {
                    if (tool >= 0) StartDraw(p); else { mode = 2; HideBars(); }
                    return;
                }
            }
            ResetSel();
            mode = 1;
            sel = new Rectangle(p, Size.Empty);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Point p = e.Location;
            if (mode == 0)
            {
                int h = HitHandle(p);
                if (h == 0 || h == 4) Cursor = Cursors.SizeNWSE;
                else if (h == 2 || h == 6) Cursor = Cursors.SizeNESW;
                else if (h == 1 || h == 5) Cursor = Cursors.SizeNS;
                else if (h == 3 || h == 7) Cursor = Cursors.SizeWE;
                else if (hasSel && sel.Contains(p) && (tool < 0 || tool == 4) && HitText(p) != null) Cursor = Cursors.Hand;
                else if (hasSel && sel.Contains(p) && tool < 0) Cursor = Cursors.SizeAll;
                else Cursor = Cursors.Cross;
                return;
            }
            Rectangle old = sel;
            bool hadSel = hasSel;
            int dx = p.X - pDown.X, dy = p.Y - pDown.Y;
            if (mode == 1)
            {
                sel = Rectangle.Intersect(ShotAnn.Norm(pDown, p), bounds);
                hasSel = sel.Width > 0 && sel.Height > 0;
            }
            else if (mode == 2)
            {
                int nx = Math.Max(0, Math.Min(bounds.Width - selDown.Width, selDown.X + dx));
                int ny = Math.Max(0, Math.Min(bounds.Height - selDown.Height, selDown.Y + dy));
                sel = new Rectangle(nx, ny, selDown.Width, selDown.Height);
            }
            else if (mode == 3)
            {
                int l = selDown.Left, t = selDown.Top, r = selDown.Right, b = selDown.Bottom;
                if (hnd == 0 || hnd == 6 || hnd == 7) l += dx;
                if (hnd == 0 || hnd == 1 || hnd == 2) t += dy;
                if (hnd == 2 || hnd == 3 || hnd == 4) r += dx;
                if (hnd == 4 || hnd == 5 || hnd == 6) b += dy;
                sel = Rectangle.Intersect(Rectangle.FromLTRB(Math.Min(l, r), Math.Min(t, b), Math.Max(l, r), Math.Max(t, b)), bounds);
            }
            else if (mode == 5)
            {
                textRect = Rectangle.Intersect(ShotAnn.Norm(pDown, p), sel);
            }
            else if (mode == 6 && dragAnn != null)
            {
                int bw = Math.Abs(annD1.X - annD0.X), bh = Math.Abs(annD1.Y - annD0.Y);
                int nx = Math.Max(sel.Left, Math.Min(sel.Right - bw, annD0.X + dx));
                int ny = Math.Max(sel.Top, Math.Min(sel.Bottom - bh, annD0.Y + dy));
                dragAnn.Pts[0] = new Point(nx, ny);
                dragAnn.Pts[1] = new Point(nx + bw, ny + bh);
            }
            else if (mode == 4 && cur != null)
            {
                if (cur.Kind <= 1)
                {
                    Point lp = cur.Pts[cur.Pts.Count - 1];
                    if (Math.Abs(p.X - lp.X) + Math.Abs(p.Y - lp.Y) < 2) return;
                    cur.Pts.Add(p);
                }
                else cur.Pts[1] = p;
            }
            if (mode == 4 || mode == 5 || mode == 6) { Rectangle u = sel; u.Inflate(UI.D(6), UI.D(6)); Invalidate(u); }
            else if (!hadSel) Invalidate();
            else Invalidate(Rectangle.Union(Outer(old), Outer(sel)));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (mode == 1)
            {
                if (sel.Width < 4 || sel.Height < 4) { hasSel = false; sel = Rectangle.Empty; }
                else PlaceBars();
            }
            else if (mode == 2 || mode == 3) PlaceBars();
            else if (mode == 6) dragAnn = null;
            else if (mode == 5)
            {
                Rectangle r = textRect;
                if (r.Height < UI.D(14))
                {
                    int h = UI.D(34);
                    int w = Math.Max(UI.D(60), Math.Min(UI.D(220), sel.Right - pDown.X));
                    int y = Math.Min(pDown.Y, sel.Bottom - h);
                    r = new Rectangle(pDown.X, Math.Max(sel.Top, y), w, h);
                }
                textRect = Rectangle.Empty;
                mode = 0;
                OpenEditor(r);
                Invalidate();
                return;
            }
            else if (mode == 4 && cur != null)
            {
                bool ok;
                if (cur.Kind <= 1) ok = true;
                else ok = Math.Abs(cur.Pts[1].X - cur.Pts[0].X) > 3 || Math.Abs(cur.Pts[1].Y - cur.Pts[0].Y) > 3;
                if (ok) items.Add(cur);
                cur = null;
            }
            mode = 0;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.DrawImageUnscaled(dim, 0, 0);
            if (!hasSel)
            {
                string hint = Loc.T("Выделите область мышью. Esc — отмена.");
                Size hs = TextRenderer.MeasureText(hint, Font);
                Screen sc = Screen.FromPoint(Cursor.Position);
                int hx = sc.Bounds.X - vs.X + (sc.Bounds.Width - hs.Width) / 2;
                int hy = sc.Bounds.Y - vs.Y + UI.D(40);
                Rectangle hr = new Rectangle(hx - 10, hy - 4, hs.Width + 20, hs.Height + 8);
                using (SolidBrush hb = new SolidBrush(Color.FromArgb(190, 0, 0, 0))) g.FillRectangle(hb, hr);
                TextRenderer.DrawText(g, hint, Font, new Point(hx, hy), Color.White);
                return;
            }
            Rectangle r = sel;
            if (r.Width < 1 || r.Height < 1) return;
            g.DrawImage(bmp, r.X, r.Y, r, GraphicsUnit.Pixel);
            GraphicsState st = g.Save();
            g.SetClip(r);
            foreach (ShotAnn a in items) ShotAnn.Draw(g, bmp, a);
            if (cur != null) ShotAnn.Draw(g, bmp, cur);
            g.Restore(st);
            using (Pen pen = new Pen(Theme.C(7), 2f)) g.DrawRectangle(pen, r);
            if (mode == 5 && textRect.Width > 0 && textRect.Height > 0)
                using (Pen dp = new Pen(Color.White, 1f))
                {
                    dp.DashStyle = DashStyle.Dash;
                    g.DrawRectangle(dp, textRect);
                }
            if (editing)
            {
                int luma = (edCol.R * 3 + edCol.G * 6 + edCol.B) / 10;
                int tint = luma > 140 ? 0 : 255;
                using (SolidBrush fb = new SolidBrush(Color.FromArgb(40, tint, tint, tint))) g.FillRectangle(fb, edRect);
                using (Pen dp2 = new Pen(Color.FromArgb(170, 255, 255, 255), 1f))
                {
                    dp2.DashStyle = DashStyle.Dash;
                    g.DrawRectangle(dp2, edRect);
                }
                GraphicsState st2 = g.Save();
                g.SetClip(sel);
                ShotAnn.DrawText(g, edText, edRect.Location, edRect.Height, edCol);
                if (caretOn)
                {
                    float cx = edRect.X + 2 + ShotAnn.TextWidth(g, edText.Substring(0, edCaret), edRect.Height);
                    using (Pen cp = new Pen(edCol, 2f)) g.DrawLine(cp, cx, edRect.Y + 3, cx, edRect.Bottom - 3);
                }
                g.Restore(st2);
            }
            if (mode != 4 && mode != 5)
            {
                int hs2 = UI.D(4);
                using (SolidBrush wb = new SolidBrush(Color.White))
                using (Pen hp = new Pen(Theme.C(7)))
                    for (int i = 0; i < 8; i++)
                    {
                        Point h = HP(i, r);
                        Rectangle hr2 = new Rectangle(h.X - hs2, h.Y - hs2, hs2 * 2, hs2 * 2);
                        g.FillRectangle(wb, hr2);
                        g.DrawRectangle(hp, hr2);
                    }
            }
            string txt = r.Width.ToString() + " × " + r.Height.ToString();
            Size ts = TextRenderer.MeasureText(txt, Font);
            int ty = r.Top - ts.Height - 8 < 0 ? r.Top + 4 : r.Top - ts.Height - 8;
            Rectangle tr = new Rectangle(r.Left, ty, ts.Width + 10, ts.Height + 4);
            using (SolidBrush bb = new SolidBrush(Color.FromArgb(200, 0, 0, 0))) g.FillRectangle(bb, tr);
            TextRenderer.DrawText(g, txt, Font, new Point(tr.Left + 5, tr.Top + 2), Color.White);
        }
    }


    class NotifyToast : Form
    {
        static NotifyToast current;
        readonly string title, body, path;
        System.Windows.Forms.Timer anim;
        int t0;

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000088;
                return cp;
            }
        }

        public static void Popup(string title, string body, string path)
        {
            try
            {
                if (current != null && !current.IsDisposed) current.Close();
                NotifyToast t = new NotifyToast(title, body, path);
                current = t;
                t.Show();
            }
            catch { }
        }

        NotifyToast(string ttl, string bd, string p)
        {
            title = ttl; body = bd; path = p;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            DoubleBuffered = true;
            BackColor = Theme.C(4);
            Size = new Size(UI.D(400), UI.D(78));
            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(wa.Right - Width - UI.D(16), wa.Bottom - Height - UI.D(16));
            if (!string.IsNullOrEmpty(path)) Cursor = Cursors.Hand;
            using (GraphicsPath gp = UI.Round(new Rectangle(0, 0, Width, Height), UI.D(18)))
                Region = new Region(gp);
            Opacity = 0;
            Click += delegate { OpenFolder(); };
            t0 = Environment.TickCount;
            anim = new System.Windows.Forms.Timer();
            anim.Interval = 16;
            anim.Tick += delegate {
                int el = Environment.TickCount - t0;
                if (el < 180) Opacity = el / 180.0;
                else if (el < 3800) Opacity = 1.0;
                else if (el < 4100) Opacity = Math.Max(0.0, 1.0 - (el - 3800) / 300.0);
                else Close();
            };
            anim.Start();
        }

        void OpenFolder()
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    Process.Start("explorer.exe", "/select,\"" + path + "\"");
            }
            catch { }
            Close();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (anim != null) { anim.Stop(); anim.Dispose(); anim = null; }
            if (current == this) current = null;
            base.OnFormClosed(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (SolidBrush ab = new SolidBrush(Theme.C(7)))
                g.FillRectangle(ab, UI.D(14), UI.D(16), UI.D(4), Height - UI.D(32));
            g.SmoothingMode = SmoothingMode.Default;
            Rectangle tr = new Rectangle(UI.D(30), UI.D(12), Width - UI.D(46), UI.D(26));
            TextRenderer.DrawText(g, title, UI.F(11f, FontStyle.Bold), tr, Theme.C(11),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            Rectangle br = new Rectangle(UI.D(30), UI.D(40), Width - UI.D(46), UI.D(26));
            TextRenderer.DrawText(g, body, UI.F(9.5f, FontStyle.Regular), br, Theme.C(9),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.PathEllipsis | TextFormatFlags.NoPrefix);
            using (Pen pen = new Pen(Theme.C(10)))
                g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    class AboutDialog
    {
        static string LogPath()
        {
            string best = null;
            DateTime bt = DateTime.MinValue;
            string[] c = { Path.Combine(Setup.DataDir, "error.log"), Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "error.log") };
            foreach (string f in c)
            {
                try
                {
                    if (!File.Exists(f)) continue;
                    DateTime t = File.GetLastWriteTime(f);
                    if (best == null || t > bt) { best = f; bt = t; }
                }
                catch { }
            }
            return best;
        }

        static void Open(string target, string args)
        {
            try { Process.Start(new ProcessStartInfo(target, args) { UseShellExecute = true }); } catch { }
        }

        public static void Show(Form owner)
        {
            Version v = null;
            try { v = Assembly.GetExecutingAssembly().GetName().Version; } catch { }
            DateTime built = DateTime.Now;
            try { built = File.GetLastWriteTime(Application.ExecutablePath); } catch { }
            string ver = (v != null && (v.Major + v.Minor + v.Build + v.Revision) > 0) ? v.ToString() : built.ToString("yyyy.MM.dd");
            string log = LogPath();
            string[][] rows = {
                new string[] { Loc.T("Версия:"), ver },
                new string[] { Loc.T("Дата сборки:"), built.ToString("dd.MM.yyyy HH:mm") },
                new string[] { ".NET:", Environment.Version.ToString() },
                new string[] { "Windows:", Environment.OSVersion.VersionString },
                new string[] { Loc.T("Папка данных:"), Setup.DataDir },
                new string[] { Loc.T("Лог ошибок:"), log ?? Loc.T("нет записей") }
            };
            using (Form f = new Form())
            {
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = owner != null && owner.Visible ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen;
                f.MaximizeBox = false; f.MinimizeBox = false; f.ShowInTaskbar = false;
                f.Text = Loc.T("О программе");
                try { f.Icon = owner.Icon; } catch { }
                f.BackColor = Theme.C(1);
                f.ClientSize = new Size(UI.D(640), UI.D(410));

                Label t = new Label();
                t.AutoSize = true;
                t.Font = UI.F(18f, FontStyle.Bold);
                t.ForeColor = Theme.C(11);
                t.BackColor = Color.Transparent;
                t.Text = "PC Boost";
                t.Left = UI.D(24); t.Top = UI.D(18);
                Label sub = new Label();
                sub.AutoSize = true;
                sub.Font = UI.F(10f, FontStyle.Regular);
                sub.ForeColor = Theme.C(9);
                sub.BackColor = Color.Transparent;
                sub.Text = Loc.T("Порядок на вашем ПК");
                sub.Left = UI.D(26); sub.Top = UI.D(56);
                f.Controls.Add(t);
                f.Controls.Add(sub);

                int y = UI.D(98);
                System.Text.StringBuilder info = new System.Text.StringBuilder("PC Boost\r\n");
                foreach (string[] r in rows)
                {
                    Label k = new Label();
                    k.AutoSize = false;
                    k.Font = UI.F(10f, FontStyle.Bold);
                    k.ForeColor = Theme.C(8);
                    k.BackColor = Color.Transparent;
                    k.Text = r[0];
                    k.Left = UI.D(24); k.Top = y; k.Width = UI.D(150); k.Height = UI.D(24);
                    Label val = new Label();
                    val.AutoSize = false;
                    val.AutoEllipsis = true;
                    val.Font = UI.F(10f, FontStyle.Regular);
                    val.ForeColor = Theme.C(9);
                    val.BackColor = Color.Transparent;
                    val.Text = r[1];
                    val.Left = UI.D(178); val.Top = y; val.Width = UI.D(438); val.Height = UI.D(24);
                    f.Controls.Add(k);
                    f.Controls.Add(val);
                    info.Append(r[0] + " " + r[1] + "\r\n");
                    y += UI.D(28);
                }

                GradButton bLog = new GradButton();
                bLog.Pill = true; bLog.NoFocus();
                bLog.Text = "Открыть лог ошибок";
                bLog.Width = UI.D(200); bLog.Height = UI.D(42);
                bLog.Left = UI.D(24); bLog.Top = UI.D(300);
                bLog.Font = UI.F(10f, FontStyle.Bold);
                bLog.C1 = Theme.C(12); bLog.C2 = Theme.C(13); bLog.ForeColor = Theme.C(14);
                bLog.Click += delegate {
                    string lp = LogPath();
                    if (lp == null) { MessageBox.Show(f, Loc.T("Лог ошибок пуст: ошибок не было."), Loc.T("О программе"), MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
                    Open("notepad.exe", "\"" + lp + "\"");
                };
                GradButton bDir = new GradButton();
                bDir.Pill = true; bDir.NoFocus();
                bDir.Text = "Папка данных";
                bDir.Width = UI.D(170); bDir.Height = UI.D(42);
                bDir.Left = UI.D(236); bDir.Top = UI.D(300);
                bDir.Font = UI.F(10f, FontStyle.Bold);
                bDir.C1 = Theme.C(15); bDir.C2 = Theme.C(16); bDir.Outline = Theme.C(17); bDir.ForeColor = Theme.C(8);
                bDir.Click += delegate {
                    try { Directory.CreateDirectory(Setup.DataDir); } catch { }
                    Open("explorer.exe", "\"" + Setup.DataDir + "\"");
                };
                GradButton bCopy = new GradButton();
                bCopy.Pill = true; bCopy.NoFocus();
                bCopy.Text = "Копировать сведения";
                bCopy.Width = UI.D(200); bCopy.Height = UI.D(42);
                bCopy.Left = UI.D(418); bCopy.Top = UI.D(300);
                bCopy.Font = UI.F(10f, FontStyle.Bold);
                bCopy.C1 = Theme.C(15); bCopy.C2 = Theme.C(16); bCopy.Outline = Theme.C(17); bCopy.ForeColor = Theme.C(8);
                bCopy.Click += delegate {
                    try { Clipboard.SetText(info.ToString()); bCopy.Text = "Скопировано"; } catch { }
                };
                GradButton bClose = new GradButton();
                bClose.Pill = true; bClose.NoFocus();
                bClose.Text = "Закрыть";
                bClose.Width = UI.D(140); bClose.Height = UI.D(42);
                bClose.Left = UI.D(24); bClose.Top = UI.D(352);
                bClose.Font = UI.F(10f, FontStyle.Bold);
                bClose.C1 = Theme.C(15); bClose.C2 = Theme.C(16); bClose.Outline = Theme.C(17); bClose.ForeColor = Theme.C(8);
                bClose.Click += delegate { f.DialogResult = DialogResult.OK; };
                f.CancelButton = null;
                f.KeyPreview = true;
                f.KeyDown += delegate(object o, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) f.DialogResult = DialogResult.Cancel; };
                f.Controls.Add(bLog); f.Controls.Add(bDir); f.Controls.Add(bCopy); f.Controls.Add(bClose);
                f.ShowDialog(owner);
            }
        }
    }

    static class CloseDialog
    {
        public static int Ask(Form owner, out bool remember)
        {
            int result = 0;
            bool rem = false;
            using (Form f = new Form())
            {
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = owner.Visible ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen;
                f.MaximizeBox = false; f.MinimizeBox = false; f.ShowInTaskbar = false;
                f.Text = "PC Boost";
                try { f.Icon = owner.Icon; } catch { }
                f.BackColor = Theme.C(1);
                f.ClientSize = new Size(UI.D(500), UI.D(210));

                Label t = new Label();
                t.AutoSize = true;
                t.Font = UI.F(13f, FontStyle.Bold);
                t.ForeColor = Theme.C(11);
                t.BackColor = Color.Transparent;
                t.Text = Loc.T("Как закрывать приложение?");
                t.Left = UI.D(24); t.Top = UI.D(20);
                Label d = new Label();
                d.AutoSize = false;
                d.Font = UI.F(10f, FontStyle.Regular);
                d.ForeColor = Theme.C(9);
                d.BackColor = Color.Transparent;
                d.Text = Loc.T("Можно свернуть программу в трей: горячие клавиши и оверлей продолжат работать. Или закрыть её полностью.");
                d.Left = UI.D(24); d.Top = UI.D(56); d.Width = UI.D(452); d.Height = UI.D(54);
                CheckBox chk = new CheckBox();
                chk.AutoSize = true;
                chk.Font = UI.F(10f, FontStyle.Regular);
                chk.ForeColor = Theme.C(8);
                chk.BackColor = Color.Transparent;
                chk.Text = Loc.T("Запомнить мой выбор");
                chk.Left = UI.D(24); chk.Top = UI.D(114);

                GradButton bTray = new GradButton();
                bTray.Pill = true; bTray.NoFocus();
                bTray.Text = "Свернуть в трей";
                bTray.Width = UI.D(220); bTray.Height = UI.D(42);
                bTray.Left = UI.D(24); bTray.Top = UI.D(152);
                bTray.Font = UI.F(10f, FontStyle.Bold);
                bTray.C1 = Theme.C(12); bTray.C2 = Theme.C(13); bTray.ForeColor = Theme.C(14);
                GradButton bExit = new GradButton();
                bExit.Pill = true; bExit.NoFocus();
                bExit.Text = "Закрыть приложение";
                bExit.Width = UI.D(220); bExit.Height = UI.D(42);
                bExit.Left = UI.D(256); bExit.Top = UI.D(152);
                bExit.Font = UI.F(10f, FontStyle.Bold);
                bExit.C1 = Theme.C(15); bExit.C2 = Theme.C(16); bExit.Outline = Theme.C(17); bExit.ForeColor = Theme.C(8);
                bTray.Click += delegate { result = 1; rem = chk.Checked; f.DialogResult = DialogResult.OK; };
                bExit.Click += delegate { result = 2; rem = chk.Checked; f.DialogResult = DialogResult.OK; };
                f.Controls.Add(t); f.Controls.Add(d); f.Controls.Add(chk);
                f.Controls.Add(bTray); f.Controls.Add(bExit);
                f.ShowDialog(owner);
            }
            remember = rem;
            return result;
        }
    }

    static class Theme
    {
        public static int Cur = 0;
        static Color[][] cols;

        static readonly string[][] Hex = new string[][] {
            new string[] { "#191A1A", "#1D2324", "#131414", "#171A1B", "#222627", "#1D2021", "#151717", "#20B8CD", "#E7E7E2", "#8B9293", "#2E3334", "#FFFFFF", "#25C2D8", "#1A9DB0", "#06292E", "#2A2F30", "#252A2B", "#3A4143", "#101212", "#1E2223", "#1F2324", "#262C2D", "#1D2122", "#181C1D", "#2A9D8F", "#465052", "#303739", "#2A2E2F", "#6D7476", "#1A96AA", "#E5484D", "#F5C542", "#3FB950" },
            new string[] { "#0E0E10", "#131316", "#09090A", "#0C0C0E", "#1C1C20", "#17171A", "#0A0A0C", "#4F8CFF", "#ECECF0", "#8A8A93", "#2A2A30", "#FFFFFF", "#5B9CFF", "#3E7BE0", "#06122B", "#26262B", "#212126", "#35353B", "#080809", "#151518", "#1A1A1E", "#24242A", "#1A1A1F", "#121215", "#6AA5FF", "#4A4A52", "#2C2C32", "#26262A", "#6A6A72", "#3469C8", "#E5484D", "#F5C542", "#3FB950" },
            new string[] { "#D9DCDF", "#CFD3D7", "#E3E6E8", "#DCDFE2", "#E8EAEC", "#E0E3E5", "#E1E4E6", "#0E8FA3", "#1F2729", "#5A6469", "#BDC3C8", "#0B1214", "#12A3BA", "#0E8CA0", "#FFFFFF", "#D3D7DA", "#CBD0D3", "#AEB6BB", "#E6E8EA", "#E4E7E9", "#E4E6E8", "#CBDFE3", "#D6DADD", "#DEE1E3", "#0A7F92", "#A3ACB2", "#C4CACE", "#D0D4D7", "#8A9398", "#0B879A", "#C42B31", "#8F6200", "#1B7A32" }
        };

        public static Color[] Pal(int i)
        {
            if (cols == null)
            {
                cols = new Color[Hex.Length][];
                for (int a = 0; a < Hex.Length; a++)
                {
                    cols[a] = new Color[Hex[a].Length];
                    for (int b = 0; b < Hex[a].Length; b++) cols[a][b] = ColorTranslator.FromHtml(Hex[a][b]);
                }
            }
            return cols[i];
        }

        public static Color C(int role) { return Pal(Cur)[role]; }
    }

    class LocLabel : Label
    {
        string src = "";

        public LocLabel() { Loc.Changed += Relang; }

        void Relang() { base.Text = Loc.T(src); }

        public override string Text
        {
            get { return base.Text; }
            set { src = value ?? ""; base.Text = Loc.T(src); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Loc.Changed -= Relang;
            base.Dispose(disposing);
        }
    }

    class LocLinkLabel : LinkLabel
    {
        string src = "";

        public LocLinkLabel() { Loc.Changed += Relang; }

        void Relang() { base.Text = Loc.T(src); }

        public override string Text
        {
            get { return base.Text; }
            set { src = value ?? ""; base.Text = Loc.T(src); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Loc.Changed -= Relang;
            base.Dispose(disposing);
        }
    }

    static class UI
    {
        public static readonly float Sc = InitScale();
        public static readonly string FontName = PickFont();

        static float InitScale()
        {
            try { using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f; }
            catch { return 1f; }
        }

        static string PickFont()
        {
            string[] names = { "Segoe UI Variable Text", "Segoe UI" };
            foreach (string n in names)
            {
                try { using (FontFamily f = new FontFamily(n)) return n; }
                catch { }
            }
            return "Microsoft Sans Serif";
        }

        public static int D(int v) { return (int)Math.Round(v * Sc); }
        static readonly Dictionary<long, Font> fontCache = new Dictionary<long, Font>();
        public static Font F(float size, FontStyle st)
        {
            long k = ((long)Math.Round(size * 100) << 8) + ((int)st & 0xFF);
            lock (fontCache)
            {
                Font f;
                if (!fontCache.TryGetValue(k, out f)) { f = new Font(FontName, size, st); fontCache[k] = f; }
                return f;
            }
        }
        public static Color Hex(string h) { return ColorTranslator.FromHtml(h); }

        public static GraphicsPath Round(Rectangle r, int d)
        {
            GraphicsPath gp = new GraphicsPath();
            gp.AddArc(r.X, r.Y, d, d, 180, 90);
            gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            gp.CloseAllFigures();
            return gp;
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr h, string app, string idList);

        public static void Dark(Control c)
        {
            try { SetWindowTheme(c.Handle, Theme.Cur == 2 ? "Explorer" : "DarkMode_Explorer", null); } catch { }
        }
    }

    static class PageFile
    {
        const string KeyPath = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";

        public class Use { public string Path; public long Alloc, Cur, Peak; }
        public class Drv { public string Letter; public long FreeMb; }
        public class State
        {
            public long RamMb;
            public int Mode;
            public List<string> Entries = new List<string>();
            public List<Use> Usage = new List<Use>();
            public List<Drv> Drives = new List<Drv>();
        }

        public static string[] Split(string e, out long a, out long b)
        {
            a = 0; b = 0;
            string[] p = e.Trim().Split(' ');
            int n = p.Length;
            string path = e.Trim();
            if (n >= 3 && long.TryParse(p[n - 1], out b) && long.TryParse(p[n - 2], out a)) path = string.Join(" ", p, 0, n - 2);
            else { a = 0; b = 0; }
            return new string[] { path };
        }

        public static State Read()
        {
            State st = new State();
            try
            {
                using (ManagementObjectSearcher q = new ManagementObjectSearcher("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem"))
                    foreach (ManagementObject o in q.Get()) st.RamMb = Convert.ToInt64(o["TotalPhysicalMemory"]) / 1048576;
            }
            catch { }
            try
            {
                using (RegistryKey b = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey k = b.OpenSubKey(KeyPath))
                {
                    string[] ent = k == null ? null : k.GetValue("PagingFiles") as string[];
                    if (ent != null) foreach (string e in ent) if (!string.IsNullOrWhiteSpace(e)) st.Entries.Add(e.Trim());
                }
            }
            catch { }
            st.Mode = st.Entries.Count == 0 ? 2 : 0;
            foreach (string e in st.Entries)
            {
                long a, b;
                Split(e, out a, out b);
                if (!e.StartsWith("?:") && (a > 0 || b > 0)) st.Mode = 1;
            }
            try
            {
                using (ManagementObjectSearcher q = new ManagementObjectSearcher("SELECT Name, AllocatedBaseSize, CurrentUsage, PeakUsage FROM Win32_PageFileUsage"))
                    foreach (ManagementObject o in q.Get())
                    {
                        Use u = new Use();
                        u.Path = Convert.ToString(o["Name"]);
                        u.Alloc = Convert.ToInt64(o["AllocatedBaseSize"]);
                        u.Cur = Convert.ToInt64(o["CurrentUsage"]);
                        u.Peak = Convert.ToInt64(o["PeakUsage"]);
                        st.Usage.Add(u);
                    }
            }
            catch { }
            try
            {
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                        Drv v = new Drv();
                        v.Letter = d.Name.Substring(0, 2).ToUpperInvariant();
                        v.FreeMb = d.AvailableFreeSpace / 1048576;
                        st.Drives.Add(v);
                    }
                    catch { }
                }
            }
            catch { }
            return st;
        }

        public static List<Use> ReadUsage()
        {
            List<Use> r = new List<Use>();
            try
            {
                using (ManagementObjectSearcher q = new ManagementObjectSearcher("SELECT Name, AllocatedBaseSize, CurrentUsage, PeakUsage FROM Win32_PageFileUsage"))
                    foreach (ManagementObject o in q.Get())
                    {
                        Use u = new Use();
                        u.Path = Convert.ToString(o["Name"]);
                        u.Alloc = Convert.ToInt64(o["AllocatedBaseSize"]);
                        u.Cur = Convert.ToInt64(o["CurrentUsage"]);
                        u.Peak = Convert.ToInt64(o["PeakUsage"]);
                        r.Add(u);
                    }
            }
            catch { }
            return r;
        }

        public static void Write(List<string> entries)
        {
            using (RegistryKey b = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey k = b.OpenSubKey(KeyPath, true))
            {
                if (k == null) throw new InvalidOperationException("Memory Management");
                k.SetValue("PagingFiles", entries.ToArray(), RegistryValueKind.MultiString);
            }
        }
    }

    interface ISnapPaint { void SnapPaint(Graphics g, int x, int y); }

    static class PfDraw
    {
        public static GraphicsPath Round(Rectangle r, int rad)
        {
            int d = Math.Max(2, rad * 2);
            GraphicsPath gp = new GraphicsPath();
            gp.AddArc(r.X, r.Y, d, d, 180, 90);
            gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }
        public static readonly Font FTitle = UI.F(10.5f, FontStyle.Bold);
        public static readonly Font FDesc = UI.F(9.5f, FontStyle.Regular);
        public static readonly Font FBig = UI.F(16f, FontStyle.Bold);
        public static readonly Font FBan = UI.F(10.5f, FontStyle.Bold);
    }

    class PfModeCard : Control, ISnapPaint
    {
        public bool On;
        readonly string title, desc;
        bool hover;

        public PfModeCard(string t, string d)
        {
            title = t; desc = d;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            MouseEnter += delegate { hover = true; Invalidate(); };
            MouseLeave += delegate { hover = false; Invalidate(); };
            Loc.Changed += Relang;
        }

        void Relang() { Invalidate(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Loc.Changed -= Relang;
            base.Dispose(disposing);
        }

        public void SnapPaint(Graphics g, int x, int y)
        {
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(x + 1, y + 1, Width - 3, Height - 3);
            Color ac = Theme.C(7);
            using (GraphicsPath gp = PfDraw.Round(r, UI.D(14)))
            {
                using (LinearGradientBrush lb = new LinearGradientBrush(r, Theme.C(4), Theme.C(5), 0f)) g.FillPath(lb, gp);
                if (On || hover) using (SolidBrush tb = new SolidBrush(Color.FromArgb(On ? 40 : 18, ac))) g.FillPath(tb, gp);
                using (Pen pen = new Pen(On ? ac : Theme.C(10), On ? 2.2f : 1f)) g.DrawPath(pen, gp);
            }
            int d = UI.D(20);
            Rectangle rr = new Rectangle(r.Right - d - UI.D(14), r.Top + UI.D(14), d, d);
            using (Pen rp = new Pen(On ? ac : Theme.C(9), 1.8f)) g.DrawEllipse(rp, rr);
            if (On) using (SolidBrush rb = new SolidBrush(ac)) g.FillEllipse(rb, rr.X + UI.D(5), rr.Y + UI.D(5), d - UI.D(10), d - UI.D(10));
            g.SmoothingMode = sm;
            TextRenderer.DrawText(g, Loc.T(title), PfDraw.FTitle, new Rectangle(x + UI.D(18), y + UI.D(18), Width - UI.D(66), UI.D(26)), Theme.C(11), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(g, Loc.T(desc), PfDraw.FDesc, new Rectangle(x + UI.D(18), y + UI.D(52), Width - UI.D(36), Height - UI.D(60)), Theme.C(9), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        }

        protected override void OnPaint(PaintEventArgs e) { SnapPaint(e.Graphics, 0, 0); }
    }

    class PfSlider : Control, ISnapPaint
    {
        public int Min = 256, Max = 16384, Step = 128;
        int val = 256;
        bool drag;
        public event EventHandler ValueChanged;

        public PfSlider()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            Height = UI.D(28);
        }

        public int Value { get { return val; } }

        public void SetSilent(long v)
        {
            if (v < Min) v = Min;
            if (v > Max) v = Max;
            val = (int)v;
            Invalidate();
        }

        void FromX(int mx)
        {
            int R = UI.D(9);
            float f = (float)(mx - R) / Math.Max(1, Width - 2 * R);
            if (f < 0) f = 0;
            if (f > 1) f = 1;
            long v = Min + (long)Math.Round(f * (Max - Min) / Step) * Step;
            if (v > Max) v = Max;
            if (v < Min) v = Min;
            if (v == val) return;
            val = (int)v;
            Invalidate();
            if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
        }

        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { drag = true; Capture = true; FromX(e.X); } }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (drag) FromX(e.X); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); drag = false; Capture = false; }

        public void SnapPaint(Graphics g, int x, int y)
        {
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int R = UI.D(9), th = UI.D(6), cy = y + Height / 2;
            float f = Max > Min ? (float)(val - Min) / (Max - Min) : 0f;
            if (f < 0) f = 0;
            if (f > 1) f = 1;
            int x0 = x + R, x1 = x + Width - R;
            int tx = (int)(x0 + (x1 - x0) * f);
            Color ac = Theme.C(7);
            using (GraphicsPath tp = PfDraw.Round(new Rectangle(x0, cy - th / 2, Math.Max(2, x1 - x0), th), th / 2))
            using (SolidBrush tb = new SolidBrush(Theme.C(10))) g.FillPath(tb, tp);
            if (tx - x0 > 2)
                using (GraphicsPath fp = PfDraw.Round(new Rectangle(x0, cy - th / 2, tx - x0, th), th / 2))
                using (SolidBrush fb = new SolidBrush(ac)) g.FillPath(fb, fp);
            using (SolidBrush kb = new SolidBrush(Theme.C(11))) g.FillEllipse(kb, tx - R, cy - R, R * 2, R * 2);
            using (Pen kp = new Pen(ac, 2f)) g.DrawEllipse(kp, tx - R, cy - R, R * 2, R * 2);
            g.SmoothingMode = sm;
        }

        protected override void OnPaint(PaintEventArgs e) { SnapPaint(e.Graphics, 0, 0); }
    }

    class PfGauge : Control, ISnapPaint
    {
        public int Pct;
        public string Center = "";

        public PfGauge()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
        }

        public void SnapPaint(Graphics g, int x, int y)
        {
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int pw = UI.D(10);
            int sz = Math.Min(Width, Height) - pw - 2;
            Rectangle r = new Rectangle(x + (Width - sz) / 2, y + (Height - sz) / 2, sz, sz);
            using (Pen tp = new Pen(Theme.C(10), pw)) g.DrawEllipse(tp, r);
            if (Pct > 0)
                using (Pen ap = new Pen(Theme.C(7), pw))
                {
                    ap.StartCap = LineCap.Round; ap.EndCap = LineCap.Round;
                    g.DrawArc(ap, r, -90, Math.Max(6, Math.Min(360, Pct * 360 / 100)));
                }
            g.SmoothingMode = sm;
            TextRenderer.DrawText(g, Center, PfDraw.FBig, new Rectangle(x, y, Width, Height), Theme.C(11), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }

        protected override void OnPaint(PaintEventArgs e) { SnapPaint(e.Graphics, 0, 0); }
    }

    class PfBanner : Control, ISnapPaint
    {
        readonly string src;

        public PfBanner(string text)
        {
            src = text;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Height = UI.D(54);
            Loc.Changed += Relang;
        }

        void Relang() { Invalidate(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Loc.Changed -= Relang;
            base.Dispose(disposing);
        }

        public void SnapPaint(Graphics g, int x, int y)
        {
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color am = Color.FromArgb(255, 200, 70);
            Rectangle r = new Rectangle(x + 1, y + 1, Width - 3, Height - 3);
            using (GraphicsPath gp = PfDraw.Round(r, UI.D(12)))
            {
                using (SolidBrush fb = new SolidBrush(Color.FromArgb(48, am))) g.FillPath(fb, gp);
                using (Pen op = new Pen(Color.FromArgb(150, am), 1.5f)) g.DrawPath(op, gp);
            }
            int d = UI.D(26);
            Rectangle ic = new Rectangle(x + UI.D(16), y + (Height - d) / 2, d, d);
            using (Pen cp = new Pen(am, 2f)) g.DrawEllipse(cp, ic);
            float cx = ic.X + d / 2f;
            using (Pen lp = new Pen(am, 2.4f))
            {
                lp.StartCap = LineCap.Round; lp.EndCap = LineCap.Round;
                g.DrawLine(lp, cx, ic.Y + d * 0.24f, cx, ic.Y + d * 0.58f);
            }
            float dr = 1.6f * UI.Sc;
            using (SolidBrush db = new SolidBrush(am)) g.FillEllipse(db, cx - dr, ic.Y + d * 0.76f - dr, dr * 2, dr * 2);
            g.SmoothingMode = sm;
            TextRenderer.DrawText(g, Loc.T(src), PfDraw.FBan, new Rectangle(x + UI.D(54), y, Width - UI.D(66), Height), Theme.C(11), TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }

        protected override void OnPaint(PaintEventArgs e) { SnapPaint(e.Graphics, 0, 0); }
    }

    class TrayRenderer : ToolStripProfessionalRenderer
    {
        public TrayRenderer() { RoundedEdges = false; }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(Theme.C(1))) e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            using (GraphicsPath gp = UI.Round(r, UI.D(16)))
            using (Pen p = new Pen(Theme.C(10), 1.5f)) g.DrawPath(p, gp);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(UI.D(5), 1, e.Item.Width - UI.D(10), e.Item.Height - 2);
            using (GraphicsPath gp = UI.Round(r, UI.D(16)))
            {
                using (SolidBrush b = new SolidBrush(Color.FromArgb(52, Theme.C(7)))) g.FillPath(b, gp);
                using (Pen p = new Pen(Color.FromArgb(110, Theme.C(7)))) g.DrawPath(p, gp);
            }
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (Pen p = new Pen(Theme.C(10))) e.Graphics.DrawLine(p, UI.D(14), y, e.Item.Width - UI.D(14), y);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = e.ImageRectangle;
            float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f, u = Math.Max(4f, r.Height / 4f);
            using (Pen p = new Pen(Theme.C(7), 2.2f))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                g.DrawLines(p, new PointF[] { new PointF(cx - u, cy), new PointF(cx - u * 0.3f, cy + u * 0.7f), new PointF(cx + u, cy - u * 0.7f) });
            }
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Theme.C(7);
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (!e.Item.Enabled) e.TextColor = Theme.C(9);
            else e.TextColor = e.Item.Selected ? Theme.C(11) : Theme.C(8);
            base.OnRenderItemText(e);
        }
    }

    class ExpPreview : Control, ISnapPaint
    {
        static readonly Font FS = UI.F(8.5f, FontStyle.Regular);
        static readonly Font FM = UI.F(9f, FontStyle.Bold);
        static readonly Font FT = UI.F(10.5f, FontStyle.Bold);
        const TextFormatFlags TF = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;

        public ExpPreview()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Height = UI.D(372);
            Loc.Changed += Relang;
        }

        void Relang() { Invalidate(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Loc.Changed -= Relang;
            base.Dispose(disposing);
        }

        static void Txt(Graphics g, string s, Font f, Rectangle r, Color c)
        {
            TextRenderer.DrawText(g, Loc.T(s), f, r, c, TF);
        }

        static void Fill(Graphics g, Rectangle r, int rad, Color c)
        {
            using (GraphicsPath gp = PfDraw.Round(r, rad)) using (SolidBrush b = new SolidBrush(c)) g.FillPath(b, gp);
        }

        public void SnapPaint(Graphics g, int x, int y)
        {
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle card = new Rectangle(x + 1, y + 1, Width - 3, Height - 3);
            using (GraphicsPath gp = PfDraw.Round(card, UI.D(10)))
            {
                using (LinearGradientBrush lb = new LinearGradientBrush(card, Theme.C(4), Theme.C(5), 0f)) g.FillPath(lb, gp);
                using (Pen pen = new Pen(Theme.C(10))) g.DrawPath(pen, gp);
            }
            int pad = UI.D(16), mid = UI.D(40);
            int pw = (Width - 2 * pad - mid) / 2;
            int top = y + UI.D(46);
            Rectangle L = new Rectangle(x + pad, top, pw, Height - UI.D(46) - pad);
            Rectangle R = new Rectangle(L.Right + mid, top, pw, L.Height);
            Txt(g, "Все параметры выключены", FT, new Rectangle(L.X, y + UI.D(12), pw, UI.D(26)), Theme.C(11));
            Txt(g, "Все параметры включены", FT, new Rectangle(R.X, y + UI.D(12), pw, UI.D(26)), Theme.C(7));
            int cx = L.Right + mid / 2, cy = L.Y + L.Height / 2;
            using (Pen ap = new Pen(Theme.C(7), 2.4f))
            {
                ap.StartCap = LineCap.Round; ap.EndCap = LineCap.Round; ap.LineJoin = LineJoin.Round;
                g.DrawLine(ap, cx - UI.D(9), cy, cx + UI.D(9), cy);
                g.DrawLines(ap, new Point[] { new Point(cx + UI.D(3), cy - UI.D(6)), new Point(cx + UI.D(9), cy), new Point(cx + UI.D(3), cy + UI.D(6)) });
            }
            DrawExplorer(g, L, false);
            DrawExplorer(g, R, true);
            g.SmoothingMode = sm;
        }

        void DrawExplorer(Graphics g, Rectangle r, bool on)
        {
            Color line = Theme.C(10), txt = Theme.C(8), mut = Theme.C(9), ac = Theme.C(7);
            int deskH = UI.D(50), gap = UI.D(8), tb = UI.D(24);
            Rectangle win = new Rectangle(r.X, r.Y, r.Width, r.Height - deskH - gap);
            Fill(g, win, UI.D(8), Theme.C(1));
            using (GraphicsPath wp = PfDraw.Round(win, UI.D(8))) using (Pen p = new Pen(line)) g.DrawPath(p, wp);
            Rectangle bar = new Rectangle(win.X + 1, win.Y + 1, win.Width - 2, tb);
            Fill(g, bar, UI.D(7), Theme.C(18));
            Txt(g, "Проводник", FS, new Rectangle(bar.X + UI.D(10), bar.Y, UI.D(120), bar.Height), mut);
            for (int i = 0; i < 3; i++)
                using (SolidBrush b = new SolidBrush(i == 2 ? Color.FromArgb(200, 229, 72, 77) : mut))
                    g.FillEllipse(b, bar.Right - UI.D(14) - i * UI.D(14), bar.Y + (tb - UI.D(7)) / 2, UI.D(7), UI.D(7));

            int navW = Math.Min(UI.D(112), win.Width * 36 / 100);
            Rectangle nav = new Rectangle(win.X + 1, bar.Bottom, navW, win.Bottom - bar.Bottom - 1);
            using (SolidBrush nb = new SolidBrush(Theme.C(3))) g.FillRectangle(nb, nav);
            using (Pen p = new Pen(line)) g.DrawLine(p, nav.Right, nav.Y, nav.Right, nav.Bottom);

            string[] items = on ? new string[] { "Этот компьютер", "Корзина" } : new string[] { "Главная", "Галерея", "Этот компьютер", "Сеть" };
            int sel = on ? 0 : 0;
            int ih = on ? UI.D(20) : UI.D(26);
            int iy = nav.Y + UI.D(8);
            for (int i = 0; i < items.Length; i++)
            {
                Rectangle ir = new Rectangle(nav.X + UI.D(6), iy, nav.Width - UI.D(12), ih);
                if (i == sel) { Fill(g, ir, UI.D(5), Color.FromArgb(50, ac)); }
                using (SolidBrush ib = new SolidBrush(i == sel ? ac : mut))
                    g.FillRectangle(ib, ir.X + UI.D(6), ir.Y + (ih - UI.D(8)) / 2, UI.D(8), UI.D(8));
                Txt(g, items[i], FS, new Rectangle(ir.X + UI.D(20), ir.Y, ir.Width - UI.D(22), ih), i == sel ? Theme.C(11) : txt);
                iy += ih + UI.D(2);
            }

            Rectangle main = new Rectangle(nav.Right + UI.D(10), bar.Bottom + UI.D(6), win.Right - nav.Right - UI.D(18), win.Bottom - bar.Bottom - UI.D(10));
            Txt(g, on ? "Этот компьютер" : "Главная", FM, new Rectangle(main.X, main.Y, main.Width, UI.D(20)), Theme.C(11));
            int my = main.Y + UI.D(24);
            if (!on)
            {
                Txt(g, "Быстрый доступ", FS, new Rectangle(main.X, my, main.Width, UI.D(16)), mut);
                my += UI.D(18);
                string[] fol = { "Загрузки", "Документы", "Изображения" };
                int fw = Math.Max(UI.D(40), (main.Width - UI.D(8)) / 3);
                for (int i = 0; i < 3; i++)
                {
                    Rectangle fr = new Rectangle(main.X + i * (fw + UI.D(4)), my, fw, UI.D(22));
                    Fill(g, fr, UI.D(5), Theme.C(4));
                    Txt(g, fol[i], FS, new Rectangle(fr.X + UI.D(5), fr.Y, fr.Width - UI.D(6), fr.Height), txt);
                }
                my += UI.D(30);
                Txt(g, "Недавние файлы", FS, new Rectangle(main.X, my, main.Width, UI.D(16)), mut);
                my += UI.D(18);
                string[] fil = { "Отчёт.docx", "Фото.png", "Музыка.mp3" };
                for (int i = 0; i < 3; i++)
                {
                    using (SolidBrush b = new SolidBrush(Theme.C(4))) g.FillRectangle(b, main.X, my, UI.D(10), UI.D(10) );
                    Txt(g, fil[i], FS, new Rectangle(main.X + UI.D(16), my - UI.D(3), main.Width - UI.D(16), UI.D(16)), txt);
                    my += UI.D(20);
                }
            }
            else
            {
                Txt(g, "Устройства и диски", FS, new Rectangle(main.X, my, main.Width, UI.D(16)), mut);
                my += UI.D(18);
                string[] dn = { "Локальный диск (C:)", "Данные (D:)" };
                int[] pc = { 62, 35 };
                for (int i = 0; i < 2; i++)
                {
                    Txt(g, dn[i], FS, new Rectangle(main.X, my, main.Width, UI.D(15)), txt);
                    Rectangle tr = new Rectangle(main.X, my + UI.D(16), Math.Min(main.Width, UI.D(150)), UI.D(7));
                    Fill(g, tr, UI.D(3), Theme.C(10));
                    Fill(g, new Rectangle(tr.X, tr.Y, Math.Max(UI.D(6), tr.Width * pc[i] / 100), tr.Height), UI.D(3), ac);
                    my += UI.D(32);
                }
                Txt(g, "Недавние файлы скрыты", FS, new Rectangle(main.X, my, main.Width, UI.D(16)), mut);
            }

            string[] menu = on
                ? new string[] { "Открыть", "Открыть в новом окне", "Копировать", "Вставить", "Отправить", "Удалить", "Свойства" }
                : new string[] { "Открыть", "Копировать", "Удалить", "Показать дополнительные параметры" };
            int mh = UI.D(16), mw = Math.Min(main.Width + UI.D(8), on ? UI.D(130) : UI.D(168));
            Rectangle mr = new Rectangle(win.Right - mw - UI.D(8), win.Bottom - menu.Length * mh - UI.D(14), mw, menu.Length * mh + UI.D(8));
            Fill(g, new Rectangle(mr.X + 2, mr.Y + 3, mr.Width, mr.Height), UI.D(6), Color.FromArgb(70, 0, 0, 0));
            Fill(g, mr, UI.D(6), Theme.C(5));
            using (GraphicsPath mp = PfDraw.Round(mr, UI.D(6))) using (Pen p = new Pen(line)) g.DrawPath(p, mp);
            for (int i = 0; i < menu.Length; i++)
            {
                bool more = !on && i == menu.Length - 1;
                Txt(g, menu[i], FS, new Rectangle(mr.X + UI.D(8), mr.Y + UI.D(4) + i * mh, mr.Width - UI.D(12), mh), more ? ac : txt);
            }

            Rectangle desk = new Rectangle(r.X, r.Bottom - deskH, r.Width, deskH);
            using (GraphicsPath dp = PfDraw.Round(desk, UI.D(8)))
            {
                using (LinearGradientBrush lb = new LinearGradientBrush(desk, Theme.C(3), Theme.C(0), 0f)) g.FillPath(lb, dp);
                using (Pen p = new Pen(line)) g.DrawPath(p, dp);
            }
            string[] icons = on ? new string[] { "Этот компьютер", "Документы" } : new string[] { "Этот компьютер", "Документы", "Корзина" };
            int iw = UI.D(66);
            for (int i = 0; i < icons.Length; i++)
            {
                int ix = desk.X + UI.D(10) + i * iw;
                Fill(g, new Rectangle(ix + (iw - UI.D(22)) / 2, desk.Y + UI.D(6), UI.D(22), UI.D(20)), UI.D(5), (!on && i == 2) ? ac : Theme.C(9));
                Txt(g, icons[i], FS, new Rectangle(ix - UI.D(2), desk.Y + UI.D(28), iw, UI.D(16)), txt);
            }
        }

        protected override void OnPaint(PaintEventArgs e) { SnapPaint(e.Graphics, 0, 0); }
    }

    class PcPart
    {
        public string Title, Short = "", Sub = "";
        public List<string> Det = new List<string>();
        public string Url;
    }

    class PcDiagram : Control, ISnapPaint
    {
        const int N = 6;
        const float SK = 0f;
        const float SC = 0.96f;
        int pvY;
        public PcPart[] Parts = new PcPart[N];
        public int CpuTemp = -1000, GpuTemp = -1000, DiskTemp = -1000, CpuMhz = -1, GpuLoad = -1;
        public double VramUsed = -1, VramTotal = -1;
        public event EventHandler SizeNeeded;
        int hover = -1, sel = -1, ox, oy, depX, depY, cxl, slotN = 4;
        readonly Rectangle[] hit = new Rectangle[N];
        readonly Rectangle[] card = new Rectangle[N];
        readonly Rectangle[] cardLink = new Rectangle[N];
        readonly Point[] anchor = new Point[N];
        Rectangle caseR, linkHit, psuR, mbR, cpuR, gpuR, ssdR;
        readonly Rectangle[] slots = new Rectangle[8];
        static readonly string[] Names = { "Процессор", "Материнская плата", "Оперативная память", "Видеокарта", "Накопители", "Блок питания" };
        static readonly Font FH = UI.F(8.5f, FontStyle.Bold);
        static readonly Font FM = UI.F(10f, FontStyle.Bold);
        static readonly Font FS = UI.F(9.5f, FontStyle.Regular);
        static readonly Font FL = UI.F(9f, FontStyle.Bold);
        const TextFormatFlags TF = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;

        System.Windows.Forms.Timer spinTimer;
        float spin;

        public PcDiagram()
        {
            spinTimer = new System.Windows.Forms.Timer();
            spinTimer.Interval = 50;
            spinTimer.Tick += delegate
            {
                if (!Visible || !IsHandleCreated || Width < 50) return;
                spin = (spin + 16f) % 360f;
                Calc();
                Point a = Fw(new Point(caseR.X, caseR.Y)), b = Fw(new Point(caseR.Right, caseR.Bottom));
                Invalidate(Rectangle.Inflate(Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)), UI.D(14), UI.D(14)));
            };
            spinTimer.Start();
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Height = BaseH;
            Loc.Changed += Relang;
            BuildPsu();
        }

        void Relang() { BuildPsu(); Invalidate(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { Loc.Changed -= Relang; if (spinTimer != null) { spinTimer.Stop(); spinTimer.Dispose(); } }
            base.Dispose(disposing);
        }

        int BaseH { get { return UI.D(452); } }

        void BuildPsu()
        {
            PcPart p = new PcPart();
            p.Title = Names[5];
            string nm = (Settings.PsuName ?? "").Trim();
            p.Short = nm.Length > 0 ? nm : Loc.T("Не определяется автоматически");
            try
            {
                PowerStatus ps = SystemInformation.PowerStatus;
                if (ps.PowerLineStatus == PowerLineStatus.Online) { p.Sub = Loc.T("Питание: от сети"); p.Det.Add(p.Sub); }
                else if (ps.PowerLineStatus == PowerLineStatus.Offline) { p.Sub = Loc.T("Питание: от батареи"); p.Det.Add(p.Sub); }
                if ((ps.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) == 0 && ps.BatteryLifePercent <= 1f)
                    p.Det.Add(string.Format(Loc.T("Батарея: {0}%"), (int)Math.Round(ps.BatteryLifePercent * 100)));
            }
            catch { }
            p.Det.Add(Loc.T("Windows не отдаёт данные о блоке питания у настольных ПК. Укажите модель вручную."));
            Parts[5] = p;
        }

        public void SetData(List<HwInfo.Item> items)
        {
            PcPart psu = Parts[5];
            Parts = new PcPart[N];
            Parts[5] = psu;
            List<string> dsk = new List<string>(), smt = new List<string>();
            foreach (HwInfo.Item it in items)
            {
                int idx = -1;
                if (it.Title == "Процессор") idx = 0;
                else if (it.Title == "Материнская плата") idx = 1;
                else if (it.Title == "Оперативная память") idx = 2;
                else if (it.Title == "Видеокарта") idx = 3;
                else if (it.Title == "Накопители" || it.Title.IndexOf("SMART", StringComparison.OrdinalIgnoreCase) >= 0) idx = 4;
                if (idx < 0) continue;
                if (Parts[idx] == null) { Parts[idx] = new PcPart(); Parts[idx].Title = Names[idx]; }
                PcPart pt = Parts[idx];
                if (it.Short.Length > 0) { pt.Short = it.Short; pt.Sub = it.Sub; }
                else if (pt.Short.Length == 0 && it.Lines.Count > 0 && idx != 4) pt.Short = it.Lines[0];
                if (it.Sub.Length > 0 && pt.Sub.Length == 0) pt.Sub = it.Sub;
                if (idx == 4) { if (it.Title == "Накопители") dsk = it.Lines; else smt = it.Lines; }
                else pt.Det.AddRange(it.Det.Count > 0 ? it.Det : it.Lines);
                if (pt.Url == null)
                    foreach (string u in it.Urls) if (!string.IsNullOrEmpty(u)) { pt.Url = u; break; }
            }
            if (Parts[4] != null) Parts[4].Det.AddRange(MergeDisks(dsk, smt));
            DiskTemp = HwInfo.DiskTempMax;
            if (sel >= 0 && Parts[sel] == null) sel = -1;
            FixHeight();
            Invalidate();
        }

        static string NormDisk(string x)
        {
            return (x ?? "").Replace(" ", "").Replace("-", "").ToUpperInvariant();
        }

        static List<string> MergeDisks(List<string> disks, List<string> smart)
        {
            List<string> res = new List<string>();
            List<string[]> sm = new List<string[]>();
            List<string> warn = new List<string>();
            foreach (string ln in smart)
            {
                if (ln.StartsWith("      ")) { if (sm.Count > 0) sm[sm.Count - 1][2] = ln.Trim(); continue; }
                int k = ln.IndexOf(" — ");
                if (k > 0) sm.Add(new string[] { ln.Substring(0, k).Trim(), ln.Substring(k + 3).Trim(), "" });
                else if (ln.Trim().Length > 0) warn.Add(ln.Trim());
            }
            bool[] used = new bool[sm.Count];
            res.AddRange(warn);
            foreach (string d in disks)
            {
                int c = d.IndexOf(": ");
                string model = c > 0 ? d.Substring(0, c).Trim() : d.Trim();
                string rest = c > 0 ? d.Substring(c + 2).Trim() : "";
                res.Add(rest.Length > 0 ? model + " — " + rest : model);
                string n1 = NormDisk(model);
                for (int i = 0; i < sm.Count; i++)
                {
                    if (used[i]) continue;
                    string n2 = NormDisk(sm[i][0]);
                    if (n1.Length > 0 && n2.Length > 0 && (n1 == n2 || n1.Contains(n2) || n2.Contains(n1)))
                    {
                        used[i] = true;
                        string det = sm[i][1] + (sm[i][2].Length > 0 ? " · " + sm[i][2] : "");
                        res.Add("      " + det);
                        break;
                    }
                }
            }
            for (int i = 0; i < sm.Count; i++)
                if (!used[i])
                {
                    res.Add(sm[i][0] + " — " + sm[i][1]);
                    if (sm[i][2].Length > 0) res.Add("      " + sm[i][2]);
                }
            return res;
        }

        List<string> Dl(int i)
        {
            List<string> r = new List<string>();
            PcPart p = Parts[i];
            if (p != null)
                foreach (string ln in p.Det)
                {
                    int k = ln.IndexOf(": ");
                    r.Add(k > 0 && k < 28 ? Loc.T(ln.Substring(0, k)) + ": " + ln.Substring(k + 2) : ln);
                }
            int t = TempOf(i);
            if (t > -200) r.Add(Loc.T("Температура") + ": " + t + " °C");
            if (i == 0 && CpuMhz > 0) r.Add(Loc.T("Текущая частота") + ": " + CpuMhz + " МГц");
            if (i == 3)
            {
                if (GpuLoad >= 0) r.Add(Loc.T("Загрузка") + ": " + GpuLoad + " %");
                if (VramTotal > 0) r.Add(Loc.T("Занято видеопамяти") + ": " + (int)VramUsed + " / " + (int)VramTotal + " МБ");
            }
            return r;
        }

        int DetH()
        {
            if (sel < 0) return 0;
            int n = Math.Min(14, Dl(sel).Count);
            return UI.D(54 + 22 * Math.Max(1, n) + (sel == 5 ? 34 : 0));
        }

        void FixHeight()
        {
            int h = BaseH + (sel >= 0 ? DetH() + UI.D(10) : 0);
            if (Height != h)
            {
                Height = h;
                if (SizeNeeded != null) SizeNeeded(this, EventArgs.Empty);
            }
        }

        int SlotCount()
        {
            int m = HwInfo.RamModules, sl = HwInfo.RamSlots;
            int n = sl > 0 ? sl : (m <= 2 ? 2 : (m <= 4 ? 4 : 8));
            if (sl <= 0 && m <= 2) n = 4;
            return Math.Min(8, Math.Max(2, Math.Max(n, m)));
        }

        bool[] Occ(int ns)
        {
            bool[] o = new bool[ns];
            int m = Math.Min(ns, Math.Max(0, HwInfo.RamModules));
            if (m >= ns) { for (int i = 0; i < ns; i++) o[i] = true; return o; }
            int[] pr = { 1, 3, 0, 2, 5, 7, 4, 6 };
            int k = 0;
            foreach (int q in pr) if (q < ns && k < m) { o[q] = true; k++; }
            return o;
        }

        Point Fw(Point p)
        {
            float sx = cxl + (p.X - cxl) * SC, sy = pvY + (p.Y - pvY) * SC;
            return new Point((int)Math.Round(sx), (int)Math.Round(sy + SK * (sx - cxl)));
        }
        Point Inv(Point p)
        {
            float sy = p.Y - SK * (p.X - cxl);
            return new Point((int)Math.Round(cxl + (p.X - cxl) / SC), (int)Math.Round(pvY + (sy - pvY) / SC));
        }

        int ix, iy;
        readonly Rectangle[] baseR = new Rectangle[N];
        readonly Rectangle[] frontR = new Rectangle[N];
        readonly int[] pdx = new int[N], pdy = new int[N];
        Rectangle towerR, rearFanR, ioR;

        int Dy(int dx) { return depX == 0 ? 0 : (int)Math.Round(dx * depY / (double)depX); }
        readonly Rectangle[] frontFanR = new Rectangle[3];

        void Calc()
        {
            int W = Width;
            int cwid = Math.Max(UI.D(170), Math.Min(UI.D(310), (W - UI.D(330)) / 2));
            depX = 0; depY = 0;
            for (int i = 0; i < N; i++) pdx[i] = 0;
            for (int i = 0; i < N; i++) pdy[i] = Dy(pdx[i]);
            int cw = UI.D(262);
            int ch = UI.D(318);
            caseR = new Rectangle((W - cw - depX) / 2, UI.D(44) + depY, cw, ch);
            cxl = caseR.X + caseR.Width / 2;
            pvY = caseR.Y + caseR.Height / 2;
            ix = depX * 60 / 100; iy = -depY * 60 / 100;
            mbR = new Rectangle(caseR.X + UI.D(8) - ix, caseR.Y + UI.D(28), UI.D(170), UI.D(206));
            psuR = new Rectangle(mbR.X, caseR.Bottom - UI.D(68), UI.D(150), UI.D(52));
            cpuR = new Rectangle(mbR.X + mbR.Width * 26 / 100, mbR.Y + mbR.Height * 15 / 100, UI.D(48), UI.D(48));
            towerR = Rectangle.Inflate(cpuR, UI.D(8), UI.D(4));
            slotN = SlotCount();
            int sx = mbR.X + mbR.Width * 68 / 100, sy = mbR.Y + mbR.Height * 8 / 100, sh = mbR.Height * 31 / 100;
            int avail = mbR.Right - UI.D(10) - sx;
            int sw = Math.Max(UI.D(4), Math.Min(UI.D(12), avail * 10 / (slotN * 15)));
            int sg = Math.Max(UI.D(2), sw * 45 / 100);
            for (int i = 0; i < slotN; i++) slots[i] = new Rectangle(sx + i * (sw + sg), sy, sw, sh);
            gpuR = new Rectangle(mbR.X + pdx[3] + UI.D(2), mbR.Y + mbR.Height * 46 / 100, UI.D(150), UI.D(30));
            ssdR = new Rectangle(mbR.X + UI.D(72), mbR.Y + mbR.Height * 84 / 100, UI.D(64), UI.D(16));
            rearFanR = new Rectangle(caseR.X + UI.D(12), mbR.Y + UI.D(10), UI.D(12), UI.D(54));
            ioR = new Rectangle(mbR.X - UI.D(2), mbR.Y + UI.D(10), UI.D(8), UI.D(54));
            for (int i = 0; i < 3; i++) frontFanR[i] = new Rectangle(mbR.Right + UI.D(26), caseR.Y + UI.D(16) + i * UI.D(76), UI.D(12), UI.D(66));
            baseR[0] = towerR; baseR[1] = mbR; baseR[2] = Rectangle.Union(slots[0], slots[slotN - 1]); baseR[3] = gpuR; baseR[4] = ssdR; baseR[5] = psuR;
            for (int i = 0; i < N; i++)
            {
                frontR[i] = new Rectangle(baseR[i].X - pdx[i], baseR[i].Y + pdy[i], baseR[i].Width, baseR[i].Height);
                hit[i] = Rectangle.Inflate(Rectangle.Union(baseR[i], frontR[i]), UI.D(3), UI.D(3));
            }
            hit[1] = mbR;
            int ch2 = UI.D(92), xl = UI.D(12), xr = W - UI.D(12) - cwid, y0 = UI.D(44);
            card[0] = new Rectangle(xl, y0 + UI.D(6), cwid, ch2);
            card[1] = new Rectangle(xl, y0 + UI.D(112), cwid, ch2);
            card[5] = new Rectangle(xl, y0 + UI.D(218), cwid, ch2);
            card[2] = new Rectangle(xr, y0 + UI.D(6), cwid, ch2);
            card[3] = new Rectangle(xr, y0 + UI.D(112), cwid, ch2);
            card[4] = new Rectangle(xr, y0 + UI.D(218), cwid, ch2);
            for (int i = 0; i < N; i++)
            {
                Rectangle ar = i == 3 ? Rectangle.Union(baseR[3], frontR[3]) : frontR[i];
                anchor[i] = new Point(ar.X + ar.Width / 2 + ix, ar.Y + ar.Height / 2 + iy);
            }
            anchor[1] = new Point(mbR.X + UI.D(8) + ix, mbR.Y + mbR.Height * 33 / 100 + iy);
            anchor[3] = new Point(gpuR.Right - UI.D(40) + ix, gpuR.Y + gpuR.Height / 2 + iy);
        }

        int Active { get { return hover >= 0 ? hover : sel; } }
        int Al(int idx, int a) { return (Active < 0 || Active == idx) ? a : Math.Max(26, a * 33 / 100); }
        Rectangle O(Rectangle r) { return new Rectangle(r.X + ox, r.Y + oy, r.Width, r.Height); }
        Point O(Point p) { return new Point(p.X + ox, p.Y + oy); }

        void Fill(Graphics g, Rectangle r, int rad, Color c)
        {
            using (GraphicsPath gp = PfDraw.Round(O(r), rad)) using (SolidBrush b = new SolidBrush(c)) g.FillPath(b, gp);
        }

        void Grad(Graphics g, Rectangle r, int rad, Color c1, Color c2, float ang)
        {
            Rectangle o = O(r);
            if (o.Width < 2 || o.Height < 2) return;
            using (GraphicsPath gp = PfDraw.Round(o, rad)) using (LinearGradientBrush b = new LinearGradientBrush(o, c1, c2, ang)) g.FillPath(b, gp);
        }

        void Edge(Graphics g, Rectangle r, int rad, Color c, float w)
        {
            using (GraphicsPath gp = PfDraw.Round(O(r), rad)) using (Pen p = new Pen(c, w)) g.DrawPath(p, gp);
        }

        void Txt(Graphics g, string s, Font f, Rectangle r, Color c)
        {
            TextRenderer.DrawText(g, s, f, O(r), c, TF);
        }

        void Lbl(Graphics g, string s, Font f, Rectangle r, Color c)
        {
            using (SolidBrush b = new SolidBrush(c))
            using (StringFormat sf = new StringFormat())
            {
                sf.LineAlignment = StringAlignment.Center;
                sf.FormatFlags = StringFormatFlags.NoWrap;
                g.DrawString(s, f, b, O(r), sf);
            }
        }

        static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb(255, (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        static Color TempColor(int t)
        {
            if (t < 60) return Theme.C(32);
            if (t < 80) return Theme.C(31);
            return Theme.C(30);
        }

        void Fan(Graphics g, Point c, int r, Color col, int spokes)
        {
            using (Pen fp = new Pen(col, 1.4f))
            {
                g.DrawEllipse(fp, c.X + ox - r, c.Y + oy - r, r * 2, r * 2);
                float r2 = r * 0.34f;
                g.DrawEllipse(fp, c.X + ox - r2, c.Y + oy - r2, r2 * 2, r2 * 2);
                for (int k = 0; k < spokes; k++)
                {
                    double a = k * Math.PI * 2 / spokes + 0.35;
                    g.DrawLine(fp, c.X + ox + (float)(Math.Cos(a) * r * 0.3), c.Y + oy + (float)(Math.Sin(a) * r * 0.3), c.X + ox + (float)(Math.Cos(a + 0.55) * r * 0.92), c.Y + oy + (float)(Math.Sin(a + 0.55) * r * 0.92));
                }
            }
            using (SolidBrush hb = new SolidBrush(col)) g.FillEllipse(hb, c.X + ox - r * 0.14f, c.Y + oy - r * 0.14f, r * 0.28f, r * 0.28f);
        }

        Rectangle Box(Graphics g, Rectangle b, int dx, int dy, int idx, Color baseC, int rad, bool fins)
        {
            Rectangle f = new Rectangle(b.X - dx, b.Y + dy, b.Width, b.Height);
            int a = Al(idx, 255);
            bool on = Active == idx;
            Color ec = on ? Theme.C(7) : Theme.C(10);
            Fill(g, new Rectangle(b.X + UI.D(4), b.Y + UI.D(4), b.Width, b.Height), rad, Color.FromArgb(Al(idx, 80), 0, 0, 0));
            Point[] t = { O(new Point(b.X, b.Y)), O(new Point(b.Right, b.Y)), O(new Point(f.Right, f.Y)), O(new Point(f.X, f.Y)) };
            Point[] sd = { O(new Point(b.Right, b.Y)), O(new Point(b.Right, b.Bottom)), O(new Point(f.Right, f.Bottom)), O(new Point(f.Right, f.Y)) };
            using (SolidBrush sb = new SolidBrush(Color.FromArgb(a, Mix(baseC, Color.Black, 0.45f)))) g.FillPolygon(sb, sd);
            using (SolidBrush tb = new SolidBrush(Color.FromArgb(a, Mix(baseC, Color.White, 0.22f)))) g.FillPolygon(tb, t);
            if (fins)
                using (Pen fp = new Pen(Color.FromArgb(Al(idx, 120), Mix(baseC, Color.Black, 0.5f)), 1f))
                    for (int k = 1; k < 8; k++)
                    {
                        int x0 = b.X + k * b.Width / 8;
                        g.DrawLine(fp, O(new Point(x0, b.Y)), O(new Point(x0 - dx, b.Y + dy)));
                    }
            using (Pen ep = new Pen(Color.FromArgb(a, ec), on ? 1.8f : 1f)) { g.DrawPolygon(ep, t); g.DrawPolygon(ep, sd); }
            Grad(g, f, rad, Color.FromArgb(a, Mix(baseC, Color.White, 0.1f)), Color.FromArgb(a, baseC), 90f);
            Edge(g, f, rad, Color.FromArgb(a, ec), on ? 2.2f : 1.2f);
            return f;
        }

        void FanFlat(Graphics g, PointF c, int r, Color col, int spokes, float shx, float shy)
        {
            GraphicsState st = g.Save();
            g.TranslateTransform(c.X + ox, c.Y + oy);
            g.MultiplyTransform(new Matrix(1f, shy, shx, 1f, 0f, 0f));
            using (Pen fp = new Pen(col, 1.4f))
            {
                g.DrawEllipse(fp, -r, -r, r * 2, r * 2);
                float r2 = r * 0.34f;
                g.DrawEllipse(fp, -r2, -r2, r2 * 2, r2 * 2);
                for (int k = 0; k < spokes; k++)
                {
                    double an = k * Math.PI * 2 / spokes + 0.35;
                    g.DrawLine(fp, (float)(Math.Cos(an) * r * 0.3), (float)(Math.Sin(an) * r * 0.3), (float)(Math.Cos(an + 0.55) * r * 0.92), (float)(Math.Sin(an + 0.55) * r * 0.92));
                }
            }
            using (SolidBrush hb = new SolidBrush(col)) g.FillEllipse(hb, -r * 0.14f, -r * 0.14f, r * 0.28f, r * 0.28f);
            g.Restore(st);
        }

        static GraphicsPath RoundPoly(Point[] p, float r)
        {
            GraphicsPath gp = new GraphicsPath();
            int n = p.Length;
            PointF[] a = new PointF[n], b = new PointF[n];
            for (int i = 0; i < n; i++)
            {
                Point pr = p[(i + n - 1) % n], cu = p[i], nx = p[(i + 1) % n];
                float l1 = (float)Math.Sqrt((pr.X - cu.X) * (pr.X - cu.X) + (pr.Y - cu.Y) * (pr.Y - cu.Y));
                float l2 = (float)Math.Sqrt((nx.X - cu.X) * (nx.X - cu.X) + (nx.Y - cu.Y) * (nx.Y - cu.Y));
                float rr = Math.Min(r, Math.Min(l1, l2) / 2f);
                a[i] = new PointF(cu.X + (pr.X - cu.X) * rr / Math.Max(1f, l1), cu.Y + (pr.Y - cu.Y) * rr / Math.Max(1f, l1));
                b[i] = new PointF(cu.X + (nx.X - cu.X) * rr / Math.Max(1f, l2), cu.Y + (nx.Y - cu.Y) * rr / Math.Max(1f, l2));
            }
            PointF last = b[n - 1];
            for (int i = 0; i < n; i++)
            {
                gp.AddLine(last, a[i]);
                gp.AddBezier(a[i], p[i], p[i], b[i]);
                last = b[i];
            }
            gp.CloseFigure();
            return gp;
        }

        PointF TopPt(float u, float v)
        {
            return new PointF(caseR.X + u * caseR.Width + v * depX, caseR.Y - v * depY);
        }

        void FanNice(Graphics g, PointF c, int r, Color col, float shx, float shy, bool frame, int blades, float rot)
        {
            GraphicsState st = g.Save();
            g.TranslateTransform(c.X + ox, c.Y + oy);
            g.MultiplyTransform(new Matrix(1f, shy, shx, 1f, 0f, 0f));
            if (frame)
            {
                int fr = r + UI.D(4);
                Rectangle fq = new Rectangle(-fr, -fr, fr * 2, fr * 2);
                using (GraphicsPath fp = PfDraw.Round(fq, UI.D(6)))
                {
                    using (SolidBrush fb = new SolidBrush(Mix(Theme.C(18), Color.Black, 0.45f))) g.FillPath(fb, fp);
                    using (Pen fe = new Pen(Color.FromArgb(150, Theme.C(10)), 1.2f)) g.DrawPath(fe, fp);
                }
            }
            using (Pen glow = new Pen(Color.FromArgb(55, col), 5f)) g.DrawEllipse(glow, -r, -r, r * 2, r * 2);
            using (Pen ring = new Pen(Color.FromArgb(230, col), 2f)) g.DrawEllipse(ring, -r, -r, r * 2, r * 2);
            g.RotateTransform(rot);
            using (SolidBrush bb = new SolidBrush(Color.FromArgb(170, col)))
                for (int k = 0; k < blades; k++)
                {
                    g.FillEllipse(bb, r * 0.16f, -r * 0.17f, r * 0.74f, r * 0.34f);
                    g.RotateTransform(360f / blades);
                }
            using (SolidBrush hb = new SolidBrush(col)) g.FillEllipse(hb, -r * 0.18f, -r * 0.18f, r * 0.36f, r * 0.36f);
            g.Restore(st);
        }

        void FlatDisc(Graphics g, PointF c, float r, Color fill, Color edge, float shx, float shy)
        {
            GraphicsState st = g.Save();
            g.TranslateTransform(c.X + ox, c.Y + oy);
            g.MultiplyTransform(new Matrix(1f, shy, shx, 1f, 0f, 0f));
            using (SolidBrush fb = new SolidBrush(fill)) g.FillEllipse(fb, -r, -r, r * 2, r * 2);
            using (Pen ep = new Pen(edge, 1.4f)) g.DrawEllipse(ep, -r, -r, r * 2, r * 2);
            g.Restore(st);
        }

        int TempOf(int i)
        {
            return i == 0 ? CpuTemp : (i == 3 ? GpuTemp : (i == 4 ? DiskTemp : -1000));
        }

        public void SnapPaint(Graphics g, int x, int y)
        {
            ox = x; oy = y;
            Calc();
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color ac = Theme.C(7), line = Theme.C(10), txt = Theme.C(8), mut = Theme.C(9);
            Rectangle bg = new Rectangle(0, 0, Width - 2, BaseH - 2);
            Grad(g, bg, UI.D(12), Theme.C(4), Theme.C(5), 0f);
            using (SolidBrush dot = new SolidBrush(Color.FromArgb(28, mut)))
                for (int gx = UI.D(18); gx < Width - UI.D(10); gx += UI.D(22))
                    for (int gy = UI.D(40); gy < BaseH - UI.D(10); gy += UI.D(22))
                        g.FillRectangle(dot, gx + ox, gy + oy, 2, 2);
            Edge(g, bg, UI.D(12), line, 1f);
            Txt(g, Loc.T("Наведите на деталь или карточку. Нажмите, чтобы увидеть подробности."), FS, new Rectangle(UI.D(16), UI.D(10), Width - UI.D(32), UI.D(24)), mut);

            GraphicsState gs = g.Save();
            g.MultiplyTransform(new Matrix(SC, SK * SC, 0f, SC, (cxl + ox) * (1f - SC), (pvY + oy) * (1f - SC) - SK * SC * (cxl + ox)));

            using (GraphicsPath glp = new GraphicsPath())
            {
                glp.AddEllipse(O(Rectangle.Inflate(caseR, UI.D(60), UI.D(34))));
                using (PathGradientBrush pg = new PathGradientBrush(glp))
                {
                    pg.CenterColor = Color.FromArgb(38, ac);
                    pg.SurroundColors = new Color[] { Color.FromArgb(0, ac) };
                    g.FillPath(pg, glp);
                }
            }
            Fill(g, new Rectangle(caseR.X + UI.D(10), caseR.Bottom + UI.D(2), caseR.Width + depX - UI.D(10), UI.D(16)), UI.D(8), Color.FromArgb(55, 0, 0, 0));
            Grad(g, caseR, UI.D(22), Theme.C(3), Theme.C(18), 90f);
            GraphicsState gi = g.Save();
            using (GraphicsPath cp = PfDraw.Round(O(Rectangle.Inflate(caseR, -UI.D(2), -UI.D(2))), UI.D(20))) g.SetClip(cp, CombineMode.Intersect);
            g.TranslateTransform(ix, iy);

            Box(g, mbR, pdx[1], pdy[1], 1, Mix(Theme.C(18), ac, 0.08f), UI.D(8), false);
            using (Pen tr = new Pen(Color.FromArgb(Al(1, 80), ac), 1f))
            {
                g.DrawLines(tr, new Point[] { O(new Point(cpuR.Right + UI.D(30), cpuR.Y + UI.D(6))), O(new Point(slots[0].X - UI.D(12), cpuR.Y + UI.D(6))), O(new Point(slots[0].X - UI.D(12), slots[0].Bottom + UI.D(6))) });
                g.DrawLines(tr, new Point[] { O(new Point(cpuR.X - UI.D(10), cpuR.Bottom + UI.D(30))), O(new Point(cpuR.X - UI.D(10), gpuR.Y - UI.D(10))), O(new Point(mbR.Right - UI.D(14), gpuR.Y - UI.D(10))) });
                g.DrawLines(tr, new Point[] { O(new Point(ssdR.X - UI.D(10), ssdR.Bottom)), O(new Point(ssdR.X - UI.D(10), gpuR.Bottom + UI.D(50))), O(new Point(mbR.X + UI.D(14), gpuR.Bottom + UI.D(50))) });
            }
            Color pcbDk = Mix(Theme.C(5), Color.Black, 0.5f);
            Rectangle vrmT = Box(g, new Rectangle(mbR.X + UI.D(14), mbR.Y + UI.D(7), UI.D(90), UI.D(13)), 0, 0, 1, Mix(Theme.C(5), mut, 0.3f), UI.D(3), false);
            Rectangle vrmL = Box(g, new Rectangle(mbR.X + UI.D(10), mbR.Y + UI.D(26), UI.D(14), UI.D(62)), 0, 0, 1, Mix(Theme.C(5), mut, 0.3f), UI.D(3), false);
            using (Pen fl = new Pen(Color.FromArgb(Al(1, 110), pcbDk), 1f))
            {
                for (int k = 1; k < 20; k++) g.DrawLine(fl, O(new Point(vrmT.X + k * vrmT.Width / 20, vrmT.Y + 2)), O(new Point(vrmT.X + k * vrmT.Width / 20, vrmT.Bottom - 2)));
                for (int k = 1; k < 12; k++) g.DrawLine(fl, O(new Point(vrmL.X + 2, vrmL.Y + k * vrmL.Height / 12)), O(new Point(vrmL.Right - 2, vrmL.Y + k * vrmL.Height / 12)));
            }
            Rectangle pin24 = Box(g, new Rectangle(mbR.Right - UI.D(12), mbR.Y + UI.D(140), UI.D(8), UI.D(44)), 0, 0, 1, pcbDk, UI.D(2), false);
            for (int k = 0; k < 8; k++) Fill(g, new Rectangle(pin24.X + UI.D(2), pin24.Y + UI.D(3) + k * UI.D(5), UI.D(4), UI.D(3)), 1, Color.FromArgb(Al(1, 200), mut));
            Point[] scr = { new Point(mbR.X + UI.D(6), mbR.Y + UI.D(6)), new Point(mbR.Right - UI.D(6), mbR.Y + UI.D(6)), new Point(mbR.X + UI.D(6), mbR.Bottom - UI.D(6)), new Point(mbR.Right - UI.D(6), mbR.Bottom - UI.D(6)), new Point(mbR.X + UI.D(6), mbR.Y + mbR.Height / 2), new Point(mbR.Right - UI.D(6), mbR.Y + mbR.Height / 2 + UI.D(20)) };
            foreach (Point sp in scr) FlatDisc(g, sp, UI.D(2), Color.FromArgb(Al(1, 255), Mix(mut, Color.Black, 0.3f)), Color.FromArgb(Al(1, 200), line), 0f, 0f);
            Rectangle chip = new Rectangle(mbR.X + UI.D(14), mbR.Bottom - UI.D(46), UI.D(40), UI.D(30));
            Rectangle fch = Box(g, chip, 0, 0, 1, Mix(Theme.C(5), mut, 0.25f), UI.D(4), false);
            using (Pen cl2 = new Pen(Color.FromArgb(Al(1, 110), pcbDk), 1f))
                for (int k = 1; k < 7; k++) g.DrawLine(cl2, O(new Point(fch.X + k * fch.Width / 7, fch.Y + 3)), O(new Point(fch.X + k * fch.Width / 7, fch.Bottom - 3)));
            Fill(g, new Rectangle(gpuR.X - UI.D(10), gpuR.Bottom + UI.D(1), gpuR.Width + UI.D(10), UI.D(4)), 1, Color.FromArgb(Al(3, 170), mut));

            Color bdk2 = Mix(Theme.C(18), Color.Black, 0.55f);
            Rectangle fpsu = Box(g, psuR, pdx[5], pdy[5], 5, Mix(Theme.C(5), mut, 0.18f), UI.D(6), false);
            GraphicsState gp0 = g.Save();
            g.SetClip(O(Rectangle.Inflate(fpsu, -UI.D(2), -UI.D(2))), CombineMode.Intersect);
            Grad(g, new Rectangle(fpsu.X + UI.D(6), fpsu.Y + UI.D(5), fpsu.Width - UI.D(12), UI.D(3)), 1, Color.FromArgb(Al(5, 230), ac), Color.FromArgb(Al(5, 60), ac), 0f);
            int vn = Math.Max(1, (fpsu.Width - UI.D(70)) / UI.D(12));
            for (int k = 0; k < vn; k++)
                Fill(g, new Rectangle(fpsu.X + UI.D(54) + k * UI.D(12), fpsu.Y + UI.D(16), UI.D(6), fpsu.Height - UI.D(26)), 2, Color.FromArgb(Al(5, 190), bdk2));
            g.Restore(gp0);

            Rectangle fssd = Box(g, ssdR, pdx[4], pdy[4], 4, Mix(Theme.C(5), mut, 0.2f), UI.D(3), false);
            Fill(g, new Rectangle(fssd.Right - UI.D(7), fssd.Y + UI.D(2), UI.D(4), fssd.Height - UI.D(4)), 1, Color.FromArgb(Al(4, 220), ac));

            bool[] occ = Occ(slotN);
            for (int i = 0; i < slotN; i++)
            {
                Rectangle sl = slots[i];
                if (!occ[i])
                {
                    Fill(g, sl, UI.D(3), Color.FromArgb(Al(2, 120), Theme.C(3)));
                    Edge(g, sl, UI.D(3), Color.FromArgb(Al(2, 160), Active == 2 ? ac : line), Active == 2 ? 1.8f : 1f);
                    Fill(g, new Rectangle(sl.X + sl.Width / 2 - 1, sl.Y + sl.Height / 2 - UI.D(4), 2, UI.D(8)), 1, Color.FromArgb(Al(2, 110), mut));
                }
            }
            for (int i = 0; i < slotN; i++)
            {
                if (!occ[i]) continue;
                Rectangle fs = Box(g, slots[i], pdx[2], pdy[2], 2, Mix(Theme.C(5), mut, 0.2f), UI.D(3), false);
                Fill(g, new Rectangle(fs.X + 1, fs.Y + 1, fs.Width - 2, UI.D(5)), 2, Color.FromArgb(Al(2, 230), ac));
                for (int k = 0; k < 3; k++)
                    Fill(g, new Rectangle(fs.X + UI.D(2), fs.Y + UI.D(10) + k * (fs.Height / 3), fs.Width - UI.D(4), UI.D(7)), 1, Color.FromArgb(Al(2, 170), mut));
            }

            Box(g, cpuR, UI.D(3), Dy(UI.D(3)), 0, Mix(Theme.C(5), mut, 0.2f), UI.D(4), false);
            Rectangle ft = Box(g, towerR, pdx[0], pdy[0], 0, Mix(Theme.C(5), mut, 0.3f), UI.D(7), true);
            using (Pen fl2 = new Pen(Color.FromArgb(Al(0, 90), Mix(Theme.C(5), Color.Black, 0.5f)), 1f))
                for (int k = 1; k < 10; k++) g.DrawLine(fl2, O(new Point(ft.X + k * ft.Width / 10, ft.Y + 3)), O(new Point(ft.X + k * ft.Width / 10, ft.Bottom - 3)));
            FanNice(g, new PointF(ft.X + ft.Width / 2f, ft.Y + ft.Height / 2f), Math.Min(ft.Width, ft.Height) / 2 - UI.D(5), Color.FromArgb(Al(0, 230), Active == 0 ? ac : mut), 0f, 0f, false, 7, spin);

            Rectangle fg = Box(g, gpuR, pdx[3], pdy[3], 3, Mix(Theme.C(5), mut, 0.14f), UI.D(3), false);
            Grad(g, new Rectangle(fg.X + UI.D(3), fg.Y + UI.D(4), fg.Width - UI.D(6), UI.D(4)), 2, Color.FromArgb(Al(3, 255), ac), Color.FromArgb(Al(3, 255), Mix(ac, Color.White, 0.55f)), 0f);
            Fill(g, new Rectangle(fg.X, fg.Y - UI.D(3), UI.D(6), UI.D(32)), UI.D(2), Color.FromArgb(Al(3, 255), Mix(mut, Theme.C(5), 0.25f)));
            using (Pen bp = new Pen(Color.FromArgb(Al(3, 110), Mix(Theme.C(5), Color.Black, 0.5f)), 1f))
                for (int k = 1; k < 14; k++)
                {
                    int x0 = gpuR.X + k * gpuR.Width / 14;
                    g.DrawLine(bp, O(new Point(x0, gpuR.Y)), O(new Point(x0 - pdx[3], gpuR.Y + pdy[3])));
                }
            Point[] gtop = { O(new Point(gpuR.X + UI.D(6), gpuR.Y + UI.D(5))), O(new Point(gpuR.Right - UI.D(6), gpuR.Y + UI.D(5))), O(new Point(gpuR.Right - UI.D(6) - pdx[3] * 12 / 100, gpuR.Y + UI.D(5) + pdy[3] * 12 / 100)), O(new Point(gpuR.X + UI.D(6) - pdx[3] * 12 / 100, gpuR.Y + UI.D(5) + pdy[3] * 12 / 100)) };
            using (SolidBrush ab = new SolidBrush(Color.FromArgb(Al(3, 150), ac))) g.FillPolygon(ab, gtop);
            Fill(g, new Rectangle(gpuR.Right - UI.D(34), gpuR.Y - UI.D(5), UI.D(22), UI.D(5)), UI.D(2), Color.FromArgb(Al(3, 255), Mix(mut, Theme.C(5), 0.4f)));

            int fanR = UI.D(26), fanFr = fanR + UI.D(4);
            for (int k = 0; k < 3; k++)
                FanNice(g, new PointF(mbR.Right + (caseR.Right - mbR.Right) / 2f, mbR.Y + fanFr + k * (mbR.Height - 2 * fanFr) / 2f), fanR, Mix(mut, ac, 0.55f), 0f, 0f, true, 7, spin);

            if (Active >= 0)
                Edge(g, Rectangle.Inflate(hit[Active], UI.D(2), UI.D(2)), UI.D(8), Color.FromArgb(70, ac), 5f);
            g.Restore(gi);

            Grad(g, caseR, UI.D(22), Color.FromArgb(40, Theme.C(11)), Color.FromArgb(10, Theme.C(11)), 90f);
            Edge(g, caseR, UI.D(22), Mix(line, ac, 0.3f), 2f);
            Edge(g, Rectangle.Inflate(caseR, -UI.D(6), -UI.D(6)), UI.D(18), Color.FromArgb(50, line), 1f);
            Fill(g, new Rectangle(caseR.X + caseR.Width * 30 / 100, caseR.Y + UI.D(4), caseR.Width * 40 / 100, UI.D(3)), 2, Color.FromArgb(170, ac));
            Fill(g, new Rectangle(caseR.X + UI.D(22), caseR.Bottom, UI.D(30), UI.D(5)), 2, line);
            Fill(g, new Rectangle(caseR.Right - UI.D(52), caseR.Bottom, UI.D(30), UI.D(5)), 2, line);
            Point[] gl = { O(new Point(caseR.X + caseR.Width * 52 / 100, caseR.Y + 2)), O(new Point(caseR.X + caseR.Width * 70 / 100, caseR.Y + 2)), O(new Point(caseR.X + caseR.Width * 34 / 100, caseR.Bottom - 2)), O(new Point(caseR.X + caseR.Width * 16 / 100, caseR.Bottom - 2)) };
            using (SolidBrush glb = new SolidBrush(Color.FromArgb(16, 255, 255, 255))) g.FillPolygon(glb, gl);
            g.Restore(gs);

            for (int i = 0; i < N; i++)
            {
                bool left = (i == 0 || i == 1 || i == 5);
                int dir = left ? 1 : -1;
                Point p0 = new Point(left ? card[i].Right : card[i].X, card[i].Y + card[i].Height / 2);
                Point p3 = Fw(anchor[i]);
                int k2 = UI.D(46);
                using (Pen ap = new Pen(Color.FromArgb(Al(i, 210), ac), Active == i ? 2.4f : 1.4f))
                {
                    ap.StartCap = LineCap.Round; ap.EndCap = LineCap.Round;
                    g.DrawBezier(ap, O(p0), O(new Point(p0.X + dir * k2, p0.Y)), O(new Point(p3.X - dir * k2, p3.Y)), O(p3));
                }
                using (SolidBrush db = new SolidBrush(Color.FromArgb(Al(i, 255), ac)))
                {
                    Point t = O(p3);
                    g.FillEllipse(db, t.X - UI.D(4), t.Y - UI.D(4), UI.D(8), UI.D(8));
                }
            }

            for (int i = 0; i < N; i++)
            {
                bool on = Active == i;
                Grad(g, card[i], UI.D(10), Color.FromArgb(Al(i, 255), Theme.C(1)), Color.FromArgb(Al(i, 255), Mix(Theme.C(1), Theme.C(5), 0.6f)), 90f);
                Edge(g, card[i], UI.D(10), Color.FromArgb(Al(i, 255), on ? ac : line), on ? 2f : 1f);
                Fill(g, new Rectangle(card[i].X + UI.D(1), card[i].Y + UI.D(12), UI.D(4), card[i].Height - UI.D(24)), 2, Color.FromArgb(Al(i, 255), on ? ac : Mix(line, ac, 0.4f)));
                int tx = card[i].X + UI.D(16), tw = card[i].Width - UI.D(28);
                Txt(g, Loc.T(Names[i]).ToUpper(), FH, new Rectangle(tx, card[i].Y + UI.D(7), tw, UI.D(18)), Color.FromArgb(Al(i, 255), ac));
                int tmp = TempOf(i);
                if (tmp > -200)
                {
                    string ts = tmp + " °C";
                    int bw = TextRenderer.MeasureText(ts, FH).Width + UI.D(14);
                    Rectangle br = new Rectangle(card[i].Right - bw - UI.D(10), card[i].Y + UI.D(7), bw, UI.D(18));
                    Color tc = TempColor(tmp);
                    Fill(g, br, UI.D(9), Color.FromArgb(Al(i, 55), tc));
                    Edge(g, br, UI.D(9), Color.FromArgb(Al(i, 190), tc), 1f);
                    TextRenderer.DrawText(g, ts, FH, O(br), Color.FromArgb(Al(i, 255), tc), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                }
                PcPart pp = Parts[i];
                string l1 = pp != null && pp.Short.Length > 0 ? pp.Short : (pp != null && pp.Det.Count > 0 ? pp.Det[0] : Loc.T("Считываю..."));
                string l2 = pp != null ? pp.Sub : "";
                Txt(g, l1, FM, new Rectangle(tx, card[i].Y + UI.D(28), tw, UI.D(22)), Color.FromArgb(Al(i, 255), Theme.C(11)));
                if (l2.Length > 0) Txt(g, l2, FS, new Rectangle(tx, card[i].Y + UI.D(49), tw, UI.D(20)), Color.FromArgb(Al(i, 255), mut));
                cardLink[i] = Rectangle.Empty;
                if (pp != null && pp.Url != null)
                {
                    cardLink[i] = new Rectangle(tx, card[i].Y + UI.D(69), UI.D(140), UI.D(18));
                    Txt(g, Loc.T("Скачать драйвер") + " →", FL, cardLink[i], Color.FromArgb(Al(i, 255), ac));
                }
                else if (i == 5)
                    Txt(g, Loc.T("Нажмите, чтобы указать модель"), FL, new Rectangle(tx, card[i].Y + UI.D(69), tw, UI.D(18)), Color.FromArgb(Al(i, 255), ac));
            }

            linkHit = Rectangle.Empty;
            if (sel >= 0)
            {
                Rectangle d = new Rectangle(UI.D(10), BaseH, Width - UI.D(22), DetH());
                Fill(g, d, UI.D(10), Theme.C(3));
                Edge(g, d, UI.D(10), ac, 1.6f);
                Txt(g, Loc.T(Names[sel]).ToUpper(), FH, new Rectangle(d.X + UI.D(16), d.Y + UI.D(8), d.Width - UI.D(32), UI.D(22)), ac);
                List<string> dl = Dl(sel);
                int yy = d.Y + UI.D(32);
                if (dl.Count == 0) { Txt(g, Loc.T("Нет данных"), FS, new Rectangle(d.X + UI.D(16), yy, d.Width - UI.D(32), UI.D(22)), txt); yy += UI.D(22); }
                else
                    for (int i = 0; i < Math.Min(14, dl.Count); i++)
                    {
                        Txt(g, dl[i], FS, new Rectangle(d.X + UI.D(16), yy, d.Width - UI.D(32), UI.D(22)), txt);
                        yy += UI.D(22);
                    }
                if (sel == 5)
                {
                    linkHit = new Rectangle(d.X + UI.D(16), yy + UI.D(6), UI.D(300), UI.D(22));
                    Txt(g, Loc.T("Указать модель блока питания") + " →", FM, linkHit, ac);
                }
            }
            g.SmoothingMode = sm;
        }

        int HitTest(Point p)
        {
            for (int i = 0; i < N; i++) if (card[i].Contains(p)) return i;
            Point q = Inv(p);
            q.Offset(-ix, -iy);
            int[] order = { 0, 2, 3, 4, 5, 1 };
            foreach (int i in order) if (hit[i].Contains(q)) return i;
            return -1;
        }

        int LinkAt(Point p)
        {
            for (int i = 0; i < N; i++) if (!cardLink[i].IsEmpty && cardLink[i].Contains(p) && Parts[i] != null && Parts[i].Url != null) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Calc();
            int h = HitTest(e.Location);
            bool link = LinkAt(e.Location) >= 0 || (sel == 5 && !linkHit.IsEmpty && linkHit.Contains(e.Location));
            Cursor = (h >= 0 || link) ? Cursors.Hand : Cursors.Default;
            if (h != hover) { hover = h; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover != -1) { hover = -1; Invalidate(); }
        }

        void PromptPsu()
        {
            using (Form f = new Form())
            {
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterParent;
                f.MaximizeBox = false; f.MinimizeBox = false; f.ShowInTaskbar = false;
                f.Text = Loc.T("Блок питания");
                f.BackColor = Theme.C(1);
                f.ClientSize = new Size(UI.D(460), UI.D(150));
                Label l = new Label();
                l.AutoSize = true; l.Font = UI.F(10.5f, FontStyle.Bold); l.ForeColor = Theme.C(11); l.BackColor = Color.Transparent;
                l.Text = Loc.T("Укажите модель или мощность блока питания");
                l.Left = UI.D(20); l.Top = UI.D(18);
                TextBox tb = new TextBox();
                tb.Left = UI.D(20); tb.Top = UI.D(52); tb.Width = UI.D(420);
                tb.Font = UI.F(10f, FontStyle.Regular);
                tb.BackColor = Theme.C(19); tb.ForeColor = Theme.C(8); tb.BorderStyle = BorderStyle.FixedSingle;
                tb.Text = Settings.PsuName ?? "";
                GradButton ok = new GradButton();
                ok.Pill = true; ok.NoFocus(); ok.Text = "Сохранить";
                ok.Width = UI.D(150); ok.Height = UI.D(38); ok.Left = UI.D(20); ok.Top = UI.D(92);
                ok.Font = UI.F(10f, FontStyle.Bold);
                ok.C1 = Theme.C(12); ok.C2 = Theme.C(13); ok.ForeColor = Theme.C(14);
                GradButton cn = new GradButton();
                cn.Pill = true; cn.NoFocus(); cn.Text = "Отмена";
                cn.Width = UI.D(130); cn.Height = UI.D(38); cn.Left = UI.D(182); cn.Top = UI.D(92);
                cn.Font = UI.F(10f, FontStyle.Bold);
                cn.C1 = Theme.C(15); cn.C2 = Theme.C(16); cn.Outline = Theme.C(17); cn.ForeColor = Theme.C(8);
                ok.Click += delegate { f.DialogResult = DialogResult.OK; };
                cn.Click += delegate { f.DialogResult = DialogResult.Cancel; };
                f.Controls.Add(l); f.Controls.Add(tb); f.Controls.Add(ok); f.Controls.Add(cn);
                if (f.ShowDialog(FindForm()) == DialogResult.OK)
                {
                    Settings.PsuName = tb.Text.Replace("\r", "").Replace("\n", "").Trim();
                    Settings.Save();
                    BuildPsu();
                    FixHeight();
                    Invalidate();
                }
            }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            Calc();
            int lk = LinkAt(e.Location);
            if (lk >= 0)
            {
                try { Process.Start(Parts[lk].Url); } catch { }
                return;
            }
            if (sel == 5 && !linkHit.IsEmpty && linkHit.Contains(e.Location)) { PromptPsu(); return; }
            int h = HitTest(e.Location);
            if (h < 0) return;
            if (h == 5 && sel == 5) { PromptPsu(); return; }
            sel = (sel == h) ? -1 : h;
            FixHeight();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e) { SnapPaint(e.Graphics, 0, 0); }
    }

    class InfoIcon : Control
    {
        bool hover;
        readonly string tip;
        ToolTip tt = new ToolTip();

        public InfoIcon(string text)
        {
            tip = text;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Size = new Size(UI.D(22), UI.D(22));
            Cursor = Cursors.Default;
            tt.AutoPopDelay = 30000;
            tt.InitialDelay = 120;
            tt.ReshowDelay = 100;
            tt.ShowAlways = true;
            tt.SetToolTip(this, Loc.T(tip));
            Loc.Changed += Relang;
            MouseEnter += delegate { hover = true; Invalidate(); };
            MouseLeave += delegate { hover = false; Invalidate(); };
        }

        void Relang() { tt.SetToolTip(this, Loc.T(tip)); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { Loc.Changed -= Relang; tt.Dispose(); }
            base.Dispose(disposing);
        }

        public void PaintTo(Graphics g, int x, int y, bool hot)
        {
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color ac = Theme.C(7);
            Rectangle rc = new Rectangle(x + 1, y + 1, Width - 3, Height - 3);
            using (SolidBrush fb = new SolidBrush(Color.FromArgb(hot ? 90 : 36, ac))) g.FillEllipse(fb, rc);
            using (Pen op = new Pen(ac, Math.Max(1.5f, UI.Sc * 1.5f))) g.DrawEllipse(op, rc);
            float cx = x + Width / 2f;
            float top = y + Height * 0.26f, mid = y + Height * 0.55f, dot = y + Height * 0.73f;
            using (Pen lp = new Pen(ac, Math.Max(2f, UI.Sc * 2f)))
            {
                lp.StartCap = LineCap.Round; lp.EndCap = LineCap.Round;
                g.DrawLine(lp, cx, top, cx, mid);
            }
            float dr = Math.Max(1.2f, UI.Sc * 1.3f);
            using (SolidBrush db = new SolidBrush(ac)) g.FillEllipse(db, cx - dr, dot - dr, dr * 2, dr * 2);
            g.SmoothingMode = sm;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            PaintTo(e.Graphics, 0, 0, hover);
        }
    }

    class GradientPanel : Panel
    {
        public Color C1 = Color.Black;
        public Color C2 = Color.Black;
        public float Angle = 90f;
        public static bool Freeze = false;
        Bitmap cache;
        Size cacheSize;

        public GradientPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 2 || Height < 2) return;
            if (Freeze)
            {
                if (cache != null) { e.Graphics.DrawImage(cache, ClientRectangle); return; }
                using (SolidBrush sb = new SolidBrush(C1)) e.Graphics.FillRectangle(sb, ClientRectangle);
                return;
            }
            EnsureCache();
            e.Graphics.DrawImageUnscaled(cache, 0, 0);
        }

        void EnsureCache()
        {
            if (cache == null || cacheSize != Size)
            {
                if (cache != null) cache.Dispose();
                cache = new Bitmap(Width, Height);
                cacheSize = Size;
                using (Graphics g = Graphics.FromImage(cache))
                using (LinearGradientBrush br = new LinearGradientBrush(new Rectangle(0, 0, Width, Height), C1, C2, Angle))
                    g.FillRectangle(br, 0, 0, Width, Height);
            }
        }

        public void Prewarm()
        {
            if (Width < 2 || Height < 2 || Freeze) return;
            EnsureCache();
        }

        public void Reset()
        {
            if (cache != null) { cache.Dispose(); cache = null; }
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && cache != null) cache.Dispose();
            base.Dispose(disposing);
        }
    }

    class WinBtn : Label
    {
        public int Kind;
        bool hover;

        public WinBtn(int kind)
        {
            Kind = kind;
            AutoSize = false;
            Width = UI.D(34);
            Height = UI.D(24);
            BackColor = Color.Transparent;
            Cursor = Cursors.Default;
            MouseEnter += delegate { hover = true; Invalidate(); };
            MouseLeave += delegate { hover = false; Invalidate(); };
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            if (hover)
            {
                Color c = Kind == 2 ? Color.FromArgb(255, 229, 72, 77) : (Theme.Cur == 2 ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(40, 255, 255, 255));
                using (SolidBrush br = new SolidBrush(c))
                    g.FillRectangle(br, 0, 0, Width, Height);
            }
            int cx = Width / 2, cy = Height / 2, d = UI.D(4);
            using (Pen pen = new Pen(Theme.C(8), Math.Max(1f, UI.Sc)))
            {
                if (Kind == 0) g.DrawLine(pen, cx - d, cy + d / 2, cx + d, cy + d / 2);
                else if (Kind == 1) g.DrawRectangle(pen, cx - d, cy - d, 2 * d, 2 * d);
                else
                {
                    g.DrawLine(pen, cx - d, cy - d, cx + d, cy + d);
                    g.DrawLine(pen, cx - d, cy + d, cx + d, cy - d);
                }
            }
        }
    }

    class ToggleSwitch : Control
    {
        bool chk, userAnim;
        float pos, from, to;
        int t0;
        System.Windows.Forms.Timer tm;
        public event EventHandler CheckedChanged;

        public ToggleSwitch()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Size = new Size(UI.D(60), UI.D(30));
            Cursor = Cursors.Hand;
            BackColor = Theme.C(20);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && tm != null) { tm.Stop(); tm.Dispose(); tm = null; }
            base.Dispose(disposing);
        }

        public bool Checked
        {
            get { return chk; }
            set
            {
                if (chk == value) return;
                chk = value;
                float target = chk ? 1f : 0f;
                if (userAnim && IsHandleCreated && Visible)
                {
                    from = pos; to = target;
                    t0 = Environment.TickCount;
                    if (tm == null)
                    {
                        tm = new System.Windows.Forms.Timer();
                        tm.Interval = 15;
                        tm.Tick += delegate {
                            float k = (Environment.TickCount - t0) / 180f;
                            if (k >= 1f) { pos = to; tm.Stop(); }
                            else pos = from + (to - from) * (k * k * (3f - 2f * k));
                            Invalidate();
                        };
                    }
                    tm.Start();
                }
                else
                {
                    if (tm != null) tm.Stop();
                    pos = target;
                }
                Invalidate();
                if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
            }
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (!Enabled) return;
            userAnim = true;
            try { Checked = !Checked; }
            finally { userAnim = false; }
        }

        static int Mixi(int x, int y, float k) { return (int)(x + (y - x) * k); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            if (Width < 10 || Height < 10) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle tr = new Rectangle(0, 0, Width - 1, Height - 1);
            Color track = Color.FromArgb(255, Mixi(229, 46, pos), Mixi(72, 160, pos), Mixi(77, 67, pos));
            using (GraphicsPath gp = UI.Round(tr, Height - 1))
            using (SolidBrush br = new SolidBrush(track))
                g.FillPath(br, gp);
            int pad = UI.D(3);
            int dia = Height - 1 - 2 * pad;
            float x = pad + (Width - 1 - 2 * pad - dia) * pos;
            using (SolidBrush kb = new SolidBrush(Color.White))
                g.FillEllipse(kb, x, pad, dia, dia);
            float ca = Math.Max(0f, Math.Min(1f, (pos - 0.35f) / 0.65f));
            if (ca > 0.02f)
            {
                using (Pen pen = new Pen(Color.FromArgb((int)(255 * ca), 46, 160, 67), Math.Max(2f, UI.Sc * 2f)))
                {
                    pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                    PointF[] pts = new PointF[] {
                        new PointF(x + dia * 0.26f, pad + dia * 0.52f),
                        new PointF(x + dia * 0.44f, pad + dia * 0.70f),
                        new PointF(x + dia * 0.75f, pad + dia * 0.32f) };
                    g.DrawLines(pen, pts);
                }
            }
        }
    }

    class CatForm : Form
    {
        Image img;
        MemoryStream ms;

        public static void ShowCat(Form owner, byte[] data)
        {
            MemoryStream stream = new MemoryStream(data);
            Image image;
            try { image = Image.FromStream(stream); }
            catch { stream.Dispose(); return; }
            CatForm f = new CatForm(image, stream);
            f.Show(owner);
        }

        CatForm(Image image, MemoryStream stream)
        {
            img = image; ms = stream;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            KeyPreview = true;
            BackColor = UI.Hex("#2A9D8F");
            Padding = new Padding(3);
            double k = Math.Min(1.0, Math.Min((double)UI.D(420) / img.Width, (double)UI.D(340) / img.Height));
            ClientSize = new Size(Math.Max(UI.D(120), (int)(img.Width * k)) + 6, Math.Max(UI.D(120), (int)(img.Height * k)) + 6);
            PictureBox pb = new PictureBox();
            pb.Dock = DockStyle.Fill;
            pb.SizeMode = PictureBoxSizeMode.Zoom;
            pb.BackColor = UI.Hex("#1E2223");
            pb.Image = img;
            pb.Click += delegate { Close(); };
            Controls.Add(pb);
            KeyDown += delegate(object o, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); };
            FormClosed += delegate { pb.Image = null; img.Dispose(); ms.Dispose(); };
        }
    }

    class NavItem : LocLabel
    {
        public bool Active;
        bool hover;

        public NavItem()
        {
            AutoSize = false;
            TextAlign = ContentAlignment.MiddleLeft;
            Padding = new Padding(UI.D(18), 0, 0, 0);
            Cursor = Cursors.Hand;
            BackColor = Color.Transparent;
            MouseEnter += delegate { hover = true; Invalidate(); };
            MouseLeave += delegate { hover = false; Invalidate(); };
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Rectangle r = new Rectangle(1, 2, Width - 3, Height - 5);
            if (r.Width > 4 && r.Height > 4)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color c = Active ? Theme.C(21) : (hover ? Theme.C(22) : Theme.C(23));
                Color ln = Active ? Theme.C(24) : (hover ? Theme.C(25) : Theme.C(26));
                using (GraphicsPath gp = UI.Round(r, UI.D(7)))
                using (SolidBrush br = new SolidBrush(c))
                using (Pen pen = new Pen(ln, 1f))
                {
                    e.Graphics.FillPath(br, gp);
                    e.Graphics.DrawPath(pen, gp);
                }
            }
            base.OnPaint(e);
        }
    }

    static class Icons
    {
        static PointF Pt(Rectangle r, float x, float y) { return new PointF(r.X + x * r.Width, r.Y + y * r.Height); }

        static Pen P(Color c, Rectangle r, float w)
        {
            Pen pen = new Pen(c, Math.Max(1.5f, w * r.Width));
            pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
            return pen;
        }

        static void Line(Graphics g, Pen pen, Rectangle r, float x1, float y1, float x2, float y2)
        {
            g.DrawLine(pen, Pt(r, x1, y1), Pt(r, x2, y2));
        }

        static RectangleF Rf(Rectangle r, float x, float y, float w, float h)
        {
            return new RectangleF(r.X + x * r.Width, r.Y + y * r.Height, w * r.Width, h * r.Height);
        }

        public static void Draw(Graphics g, int id, Rectangle r, Color c, Color bg)
        {
            SmoothingMode sm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (SolidBrush br = new SolidBrush(c))
            {
                switch (id)
                {
                    case 1:
                        using (Pen pen = P(c, r, 0.2f)) Line(g, pen, r, 0.34f, 0.66f, 0.72f, 0.28f);
                        g.FillPolygon(br, new PointF[] { Pt(r, 0.1f, 0.9f), Pt(r, 0.18f, 0.6f), Pt(r, 0.4f, 0.82f) });
                        break;
                    case 2:
                        using (Pen pen = new Pen(Color.FromArgb(150, c), 0.3f * r.Width))
                        {
                            pen.StartCap = LineCap.Flat; pen.EndCap = LineCap.Flat;
                            Line(g, pen, r, 0.3f, 0.7f, 0.7f, 0.3f);
                        }
                        using (Pen pen = P(c, r, 0.1f)) Line(g, pen, r, 0.14f, 0.9f, 0.86f, 0.9f);
                        break;
                    case 3:
                        using (Pen pen = P(c, r, 0.11f))
                        {
                            pen.CustomEndCap = new AdjustableArrowCap(3f, 3f, true);
                            Line(g, pen, r, 0.2f, 0.8f, 0.8f, 0.2f);
                        }
                        break;
                    case 4:
                        using (Pen pen = P(c, r, 0.1f))
                        {
                            RectangleF rr = Rf(r, 0.17f, 0.25f, 0.66f, 0.5f);
                            g.DrawRectangle(pen, rr.X, rr.Y, rr.Width, rr.Height);
                        }
                        break;
                    case 5:
                        using (Pen pen = P(c, r, 0.13f))
                        {
                            Line(g, pen, r, 0.2f, 0.22f, 0.8f, 0.22f);
                            Line(g, pen, r, 0.5f, 0.22f, 0.5f, 0.82f);
                        }
                        break;
                    case 6:
                        for (int i = 0; i < 3; i++)
                            for (int j = 0; j < 3; j++)
                            {
                                int a = ((i + j) % 2 == 0) ? 255 : 90;
                                using (SolidBrush sb = new SolidBrush(Color.FromArgb(a, c)))
                                    g.FillRectangle(sb, Rf(r, 0.16f + i * 0.23f, 0.16f + j * 0.23f, 0.2f, 0.2f));
                            }
                        break;
                    case 7:
                        {
                            RectangleF e = Rf(r, 0.2f, 0.3f, 0.6f, 0.5f);
                            using (Pen pen = P(c, r, 0.1f)) g.DrawArc(pen, e, 0f, -200f);
                            float cx = e.X + e.Width / 2, cy = e.Y + e.Height / 2;
                            double th = 160 * Math.PI / 180.0;
                            float ex = cx + (float)Math.Cos(th) * e.Width / 2, ey = cy + (float)Math.Sin(th) * e.Height / 2;
                            float dx = (float)Math.Sin(th), dy = -(float)Math.Cos(th);
                            float sz = 0.2f * r.Width;
                            PointF tip = new PointF(ex + dx * sz * 0.9f, ey + dy * sz * 0.9f);
                            PointF b1 = new PointF(ex - dy * sz * 0.8f, ey + dx * sz * 0.8f);
                            PointF b2 = new PointF(ex + dy * sz * 0.8f, ey - dx * sz * 0.8f);
                            g.FillPolygon(br, new PointF[] { tip, b1, b2 });
                        }
                        break;
                    case 8:
                        using (Pen p1 = P(c, r, 0.05f)) Line(g, p1, r, 0.2f, 0.28f, 0.8f, 0.28f);
                        using (Pen p2 = P(c, r, 0.11f)) Line(g, p2, r, 0.2f, 0.5f, 0.8f, 0.5f);
                        using (Pen p3 = P(c, r, 0.18f)) Line(g, p3, r, 0.2f, 0.74f, 0.8f, 0.74f);
                        break;
                    case 9:
                        g.FillPolygon(br, new PointF[] { Pt(r, 0.08f, 0.5f), Pt(r, 0.92f, 0.14f), Pt(r, 0.72f, 0.88f), Pt(r, 0.5f, 0.66f), Pt(r, 0.36f, 0.82f), Pt(r, 0.34f, 0.6f) });
                        using (Pen pen = new Pen(bg, Math.Max(1.2f, 0.05f * r.Width))) Line(g, pen, r, 0.34f, 0.6f, 0.9f, 0.18f);
                        break;
                    case 10:
                        {
                            RectangleF body = Rf(r, 0.1f, 0.2f, 0.8f, 0.55f);
                            using (GraphicsPath gp = UI.Round(Rectangle.Round(body), Math.Max(4, (int)(body.Height * 0.8f))))
                                g.FillPath(br, gp);
                            using (SolidBrush eb = new SolidBrush(bg))
                            {
                                g.FillEllipse(eb, Rf(r, 0.28f, 0.37f, 0.16f, 0.2f));
                                g.FillEllipse(eb, Rf(r, 0.56f, 0.37f, 0.16f, 0.2f));
                            }
                            g.FillPolygon(br, new PointF[] { Pt(r, 0.25f, 0.7f), Pt(r, 0.18f, 0.88f), Pt(r, 0.38f, 0.74f) });
                            g.FillPolygon(br, new PointF[] { Pt(r, 0.75f, 0.7f), Pt(r, 0.82f, 0.88f), Pt(r, 0.62f, 0.74f) });
                        }
                        break;
                    case 11:
                        using (Pen pen = P(c, r, 0.08f))
                        {
                            RectangleF body = Rf(r, 0.1f, 0.38f, 0.8f, 0.34f);
                            g.DrawRectangle(pen, body.X, body.Y, body.Width, body.Height);
                            RectangleF top = Rf(r, 0.28f, 0.14f, 0.44f, 0.24f);
                            g.DrawRectangle(pen, top.X, top.Y, top.Width, top.Height);
                            g.FillRectangle(br, Rf(r, 0.28f, 0.6f, 0.44f, 0.28f));
                        }
                        break;
                    case 12:
                        using (Pen pen = P(c, r, 0.08f))
                        {
                            RectangleF back = Rf(r, 0.2f, 0.12f, 0.46f, 0.58f);
                            g.DrawRectangle(pen, back.X, back.Y, back.Width, back.Height);
                            RectangleF front = Rf(r, 0.36f, 0.3f, 0.46f, 0.58f);
                            using (SolidBrush bb = new SolidBrush(bg)) g.FillRectangle(bb, front);
                            g.DrawRectangle(pen, front.X, front.Y, front.Width, front.Height);
                        }
                        break;
                    case 13:
                        using (Pen pen = P(c, r, 0.08f))
                        {
                            RectangleF o = Rf(r, 0.15f, 0.15f, 0.7f, 0.7f);
                            g.DrawRectangle(pen, o.X, o.Y, o.Width, o.Height);
                            g.FillRectangle(br, Rf(r, 0.32f, 0.15f, 0.36f, 0.22f));
                            RectangleF lb = Rf(r, 0.3f, 0.52f, 0.4f, 0.33f);
                            g.DrawRectangle(pen, lb.X, lb.Y, lb.Width, lb.Height);
                        }
                        break;
                    case 14:
                        using (Pen pen = P(c, r, 0.11f))
                        {
                            Line(g, pen, r, 0.25f, 0.25f, 0.75f, 0.75f);
                            Line(g, pen, r, 0.75f, 0.25f, 0.25f, 0.75f);
                        }
                        break;
                }
            }
            g.SmoothingMode = sm;
        }
    }

    class GradButton : Button, ISnapPaint
    {
        Color c1 = Color.Gray, c2 = Color.DimGray, outl = Color.Empty;
        public bool Pill;
        public int Icon;
        public static bool Instant;
        bool hover, pressed, inited;

        public void NoFocus()
        {
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
        }
        Color dA, dB, dF, dO, sA, sB, sF, sO, tA, tB, tF, tO;
        System.Windows.Forms.Timer fade;
        int t0;

        public Color C1 { get { return c1; } set { c1 = value; Retarget(); } }
        public Color C2 { get { return c2; } set { c2 = value; Retarget(); } }
        public Color Outline { get { return outl; } set { outl = value; Retarget(); } }

        public override Color ForeColor
        {
            get { return base.ForeColor; }
            set { base.ForeColor = value; Retarget(); }
        }

        string src = "";

        public override string Text
        {
            get { return base.Text; }
            set { src = value ?? ""; base.Text = Loc.T(src); }
        }

        void Relang() { base.Text = Loc.T(src); }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Loc.Changed -= Relang;
                if (fade != null) { fade.Stop(); fade.Dispose(); fade = null; }
            }
            base.Dispose(disposing);
        }

        public GradButton()
        {
            Loc.Changed += Relang;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            MouseEnter += delegate { hover = true; Retarget(); };
            MouseLeave += delegate { hover = false; pressed = false; Retarget(); };
            MouseDown += delegate { pressed = true; Retarget(); };
            MouseUp += delegate { pressed = false; Retarget(); };
        }

        static Color Shift(Color c, int d)
        {
            return Color.FromArgb(c.A, Math.Max(0, Math.Min(255, c.R + d)), Math.Max(0, Math.Min(255, c.G + d)), Math.Max(0, Math.Min(255, c.B + d)));
        }

        static bool Same(Color x, Color y) { return x.ToArgb() == y.ToArgb(); }

        static Color Mix(Color x, Color y, float k)
        {
            if (x.A == 0) x = Color.FromArgb(0, y);
            if (y.A == 0) y = Color.FromArgb(0, x);
            return Color.FromArgb(
                (int)(x.A + (y.A - x.A) * k), (int)(x.R + (y.R - x.R) * k),
                (int)(x.G + (y.G - x.G) * k), (int)(x.B + (y.B - x.B) * k));
        }

        void Compute(out Color a, out Color b, out Color f, out Color o)
        {
            a = c1; b = c2; f = base.ForeColor; o = outl;
            int d = Theme.Cur == 2 ? -14 : 18;
            if (!Enabled) { a = Theme.C(27); b = Theme.C(27); f = Theme.C(28); o = Color.Empty; }
            else if (pressed) { a = Shift(a, -d); b = Shift(b, -d); }
            else if (hover) { a = Shift(a, d); b = Shift(b, d); }
        }

        void Retarget()
        {
            Color a, b, f, o;
            Compute(out a, out b, out f, out o);
            if (inited && Same(a, tA) && Same(b, tB) && Same(f, tF) && Same(o, tO)) return;
            tA = a; tB = b; tF = f; tO = o;
            if (Instant || !inited || !IsHandleCreated || !Visible || Width < 4)
            {
                dA = a; dB = b; dF = f; dO = o;
                inited = true;
                if (fade != null) fade.Stop();
                Invalidate();
                return;
            }
            sA = dA; sB = dB; sF = dF; sO = dO;
            t0 = Environment.TickCount;
            if (fade == null)
            {
                fade = new System.Windows.Forms.Timer();
                fade.Interval = 15;
                fade.Tick += delegate { FadeStep(); };
            }
            fade.Start();
        }

        void FadeStep()
        {
            float k = (Environment.TickCount - t0) / 170f;
            if (k >= 1f)
            {
                dA = tA; dB = tB; dF = tF; dO = tO;
                fade.Stop();
            }
            else
            {
                float e = k * k * (3f - 2f * k);
                dA = Mix(sA, tA, e); dB = Mix(sB, tB, e); dF = Mix(sF, tF, e); dO = Mix(sO, tO, e);
            }
            Invalidate();
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Retarget();
        }

        void PaintParent(PaintEventArgs e)
        {
            Control p = Parent;
            if (p == null) { e.Graphics.Clear(Theme.C(0)); return; }
            GraphicsState st = e.Graphics.Save();
            try
            {
                e.Graphics.TranslateTransform(-Left, -Top);
                using (PaintEventArgs pe = new PaintEventArgs(e.Graphics, new Rectangle(Left, Top, Width, Height)))
                {
                    InvokePaintBackground(p, pe);
                    InvokePaint(p, pe);
                }
            }
            catch { }
            e.Graphics.Restore(st);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 4 || Height < 4) return;
            if (!inited) Retarget();
            PaintParent(e);
            Draw(e.Graphics, 0, 0);
        }

        public void SnapPaint(Graphics g, int x, int y)
        {
            if (Width < 4 || Height < 4) return;
            if (!inited) Retarget();
            SmoothingMode sm = g.SmoothingMode;
            Draw(g, x, y);
            g.SmoothingMode = sm;
        }

        void Draw(Graphics g, int ox, int oy)
        {
            Rectangle rc = new Rectangle(ox, oy, Width - 1, Height - 1);
            int dia = Pill ? Height - 1 : Math.Min(Height - 1, UI.D(22));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath gp = UI.Round(rc, dia))
            {
                using (LinearGradientBrush br = new LinearGradientBrush(new Rectangle(ox, oy, Width, Height), dA, dB, 90f))
                    g.FillPath(br, gp);
                if (dO.A > 0)
                    using (Pen pen = new Pen(dO))
                        g.DrawPath(pen, gp);
            }
            if (Icon > 0)
            {
                int side = (int)(Math.Min(Width, Height) * 0.58f);
                Icons.Draw(g, Icon, new Rectangle(ox + (Width - side) / 2, oy + (Height - side) / 2, side, side), dF, dA);
                g.SmoothingMode = SmoothingMode.Default;
                if (Text.Length == 0) return;
            }
            g.SmoothingMode = SmoothingMode.Default;
            TextRenderer.DrawText(g, Text, Font, new Rectangle(ox, oy, Width, Height), dF,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }
    }

    static class SysMon
    {
        [DllImport("kernel32.dll")]
        static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        [StructLayout(LayoutKind.Sequential)]
        class MemStatus
        {
            public uint dwLength = (uint)Marshal.SizeOf(typeof(MemStatus));
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GlobalMemoryStatusEx([In, Out] MemStatus buf);

        static long pi, pk, pu;
        static bool has;

        static DateTime cpuAt = DateTime.MinValue;
        static int cpuLast;

        public static int Cpu()
        {
            DateTime now = DateTime.UtcNow;
            if (has && (now - cpuAt).TotalMilliseconds < 450) return cpuLast;
            long i, k, u;
            if (!GetSystemTimes(out i, out k, out u)) return 0;
            int res = 0;
            if (has)
            {
                long di = i - pi, tot = (k - pk) + (u - pu);
                if (tot > 0) res = (int)Math.Max(0, Math.Min(100, (tot - di) * 100 / tot));
            }
            pi = i; pk = k; pu = u; has = true;
            cpuAt = now; cpuLast = res;
            return res;
        }

        public static void Mem(out double usedGb, out double totalGb, out int pct)
        {
            usedGb = 0; totalGb = 0; pct = 0;
            MemStatus m = new MemStatus();
            if (!GlobalMemoryStatusEx(m)) return;
            totalGb = m.ullTotalPhys / 1073741824.0;
            usedGb = (m.ullTotalPhys - m.ullAvailPhys) / 1073741824.0;
            pct = (int)m.dwMemoryLoad;
        }


        public class MonSlow
        {
            public double CpuMhz = -1;
            public double CpuTemp = -1000;
            public string GpuName = "";
            public double VramUsedMb = -1;
            public double VramTotalMb = -1;
            public double GpuTemp = -1000;
            public int GpuLoad = -1;
            public double RamMhz = -1;
        }

        static double ramMhz = -2;

        static double RamMhz()
        {
            if (ramMhz > -2) return ramMhz;
            double best = -1;
            try
            {
                using (ManagementObjectSearcher q = new ManagementObjectSearcher("SELECT Speed, ConfiguredClockSpeed FROM Win32_PhysicalMemory"))
                    foreach (ManagementObject o in q.Get())
                    {
                        double v = 0;
                        try { v = Convert.ToDouble(o["ConfiguredClockSpeed"]); } catch { }
                        if (v <= 0) { try { v = Convert.ToDouble(o["Speed"]); } catch { } }
                        if (v > best) best = v;
                    }
            }
            catch { }
            ramMhz = best;
            return best;
        }

        static double maxMhz = -1;
        static double curMhz = -1;

        static double Num(string s, double def)
        {
            double v;
            return double.TryParse((s ?? "").Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) ? v : def;
        }

        static double CpuMhz()
        {
            try
            {
                if (maxMhz < 0)
                {
                    using (ManagementObjectSearcher q = new ManagementObjectSearcher("SELECT MaxClockSpeed, CurrentClockSpeed FROM Win32_Processor"))
                        foreach (ManagementObject o in q.Get())
                        {
                            maxMhz = Convert.ToDouble(o["MaxClockSpeed"]);
                            curMhz = Convert.ToDouble(o["CurrentClockSpeed"]);
                            break;
                        }
                }
            }
            catch { }
            if (!PdhPerf.Failed)
            {
                double pf = PdhPerf.Read();
                if (pf > 0 && maxMhz > 0) return maxMhz * pf / 100.0;
                if (!PdhPerf.Failed) return curMhz > 0 ? curMhz : maxMhz;
            }
            try
            {
                using (ManagementObjectSearcher q = new ManagementObjectSearcher("SELECT PercentProcessorPerformance FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name='_Total'"))
                    foreach (ManagementObject o in q.Get())
                    {
                        double perf = Convert.ToDouble(o["PercentProcessorPerformance"]);
                        if (perf > 0 && maxMhz > 0) return maxMhz * perf / 100.0;
                    }
            }
            catch { }
            return curMhz > 0 ? curMhz : maxMhz;
        }

        static readonly List<double> acpiHist = new List<double>();

        static double CpuTemp()
        {
            double v = CpuSensor.Read();
            if (v > -999) return v;
            double a = AcpiTemp();
            lock (acpiHist)
            {
                if (a > -999)
                {
                    acpiHist.Add(Math.Round(a, 1));
                    if (acpiHist.Count > 10) acpiHist.RemoveAt(0);
                    if (a < 25) return -1000;
                    if (acpiHist.Count >= 8)
                    {
                        double mn = double.MaxValue, mx = double.MinValue;
                        foreach (double h in acpiHist) { if (h < mn) mn = h; if (h > mx) mx = h; }
                        if (mx - mn < 0.15) return -1000;
                    }
                }
            }
            return a;
        }

        static double AcpiTemp()
        {
            try
            {
                double best = -1000;
                using (ManagementObjectSearcher q = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"))
                    foreach (ManagementObject o in q.Get())
                    {
                        double c = Convert.ToDouble(o["CurrentTemperature"]) / 10.0 - 273.15;
                        if (c > best && c > 0 && c < 150) best = c;
                    }
                if (best > -999) return best;
            }
            catch { }
            try
            {
                double best = -1000;
                using (ManagementObjectSearcher q = new ManagementObjectSearcher("SELECT Temperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation"))
                    foreach (ManagementObject o in q.Get())
                    {
                        double c = Convert.ToDouble(o["Temperature"]) - 273.15;
                        if (c > best && c > 0 && c < 150) best = c;
                    }
                if (best > -999) return best;
            }
            catch { }
            return -1000;
        }

        static Process smiProc;
        static volatile string[] smiLast;
        static DateTime smiAsked = DateTime.MinValue;
        static readonly object smiLock = new object();
        static System.Threading.Timer smiIdle;

        static string FindSmi()
        {
            string path = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
            if (File.Exists(path)) return path;
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvidia-smi.exe");
            return File.Exists(path) ? path : null;
        }

        static void StopSmi()
        {
            try { if (smiProc != null && !smiProc.HasExited) smiProc.Kill(); } catch { }
            try { if (smiProc != null) smiProc.Dispose(); } catch { }
            smiProc = null;
            smiLast = null;
        }

        public static void Shutdown()
        {
            lock (smiLock) { StopSmi(); }
        }

        static string[] Smi()
        {
            lock (smiLock)
            {
                smiAsked = DateTime.UtcNow;
                try
                {
                    if (smiProc == null || smiProc.HasExited)
                    {
                        string path = FindSmi();
                        if (path == null) return null;
                        smiLast = null;
                        ProcessStartInfo psi = new ProcessStartInfo(path, "--query-gpu=name,temperature.gpu,memory.used,memory.total,utilization.gpu --format=csv,noheader,nounits -l 1");
                        psi.UseShellExecute = false;
                        psi.CreateNoWindow = true;
                        psi.RedirectStandardOutput = true;
                        Process p = new Process();
                        p.StartInfo = psi;
                        p.OutputDataReceived += delegate(object o, DataReceivedEventArgs e) {
                            if (string.IsNullOrEmpty(e.Data)) return;
                            string[] f = e.Data.Split(',');
                            if (f.Length >= 5) smiLast = f;
                        };
                        p.Start();
                        p.BeginOutputReadLine();
                        smiProc = p;
                        if (smiIdle == null)
                            smiIdle = new System.Threading.Timer(delegate {
                                lock (smiLock)
                                {
                                    if (smiProc != null && (DateTime.UtcNow - smiAsked).TotalSeconds > 12) StopSmi();
                                }
                            }, null, 10000, 10000);
                        for (int i = 0; i < 40 && smiLast == null && !p.HasExited; i++) Thread.Sleep(50);
                    }
                }
                catch { return null; }
                return smiLast;
            }
        }

        static void GpuWmi(MonSlow r)
        {
            try
            {
                long bestTotal = 0;
                string bestName = "";
                using (ManagementObjectSearcher q = new ManagementObjectSearcher("SELECT Name, AdapterRAM FROM Win32_VideoController"))
                    foreach (ManagementObject o in q.Get())
                    {
                        string n = Convert.ToString(o["Name"]);
                        long ar = 0;
                        try { ar = Convert.ToInt64(o["AdapterRAM"]); } catch { }
                        long t = HwInfo.GpuMemory(n, ar);
                        if (bestName == "" || t > bestTotal) { bestTotal = t; bestName = n; }
                    }
                r.GpuName = bestName;
                if (bestTotal > 0) r.VramTotalMb = bestTotal / 1048576.0;
            }
            catch { }
            try
            {
                double used = -1;
                using (ManagementObjectSearcher q = new ManagementObjectSearcher("SELECT DedicatedUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUAdapterMemory"))
                    foreach (ManagementObject o in q.Get())
                    {
                        double u = Convert.ToDouble(o["DedicatedUsage"]) / 1048576.0;
                        if (u > used) used = u;
                    }
                r.VramUsedMb = used;
            }
            catch { }
        }

        public static MonSlow Slow(bool cpu, bool ram, bool gpu)
        {
            MonSlow r = new MonSlow();
            if (cpu) { r.CpuMhz = CpuMhz(); r.CpuTemp = CpuTemp(); }
            if (ram) r.RamMhz = RamMhz();
            if (gpu)
            {
                string[] f = Smi();
                if (f != null)
                {
                    r.GpuName = f[0].Trim();
                    r.GpuTemp = Num(f[1], -1000);
                    r.VramUsedMb = Num(f[2], -1);
                    r.VramTotalMb = Num(f[3], -1);
                    r.GpuLoad = (int)Num(f[4], -1);
                }
                else GpuWmi(r);
            }
            return r;
        }
    }

    static class PdhPerf
    {
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        static extern uint PdhOpenQuery(string src, IntPtr user, out IntPtr q);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern uint PdhAddEnglishCounterW(IntPtr q, string path, IntPtr user, out IntPtr c);
        [DllImport("pdh.dll")]
        static extern uint PdhCollectQueryData(IntPtr q);
        [DllImport("pdh.dll")]
        static extern uint PdhGetFormattedCounterValue(IntPtr c, uint fmt, out uint type, out PdhVal v);

        [StructLayout(LayoutKind.Explicit)]
        struct PdhVal
        {
            [FieldOffset(0)] public uint Status;
            [FieldOffset(8)] public double D;
        }

        static IntPtr query, counter;
        static bool init, failed;
        static readonly object gate = new object();

        public static bool Failed { get { return failed; } }

        public static double Read()
        {
            lock (gate)
            {
                if (failed) return -1;
                try
                {
                    if (!init)
                    {
                        init = true;
                        if (PdhOpenQuery(null, IntPtr.Zero, out query) != 0) { failed = true; return -1; }
                        if (PdhAddEnglishCounterW(query, @"\Processor Information(_Total)\% Processor Performance", IntPtr.Zero, out counter) != 0) { failed = true; return -1; }
                        PdhCollectQueryData(query);
                        return -1;
                    }
                    if (PdhCollectQueryData(query) != 0) return -1;
                    uint type;
                    PdhVal v;
                    if (PdhGetFormattedCounterValue(counter, 0x200, out type, out v) != 0 || v.Status != 0) return -1;
                    return v.D;
                }
                catch { failed = true; return -1; }
            }
        }
    }

    static class CpuSensor
    {
        static object comp;
        static bool tried, ok, pawnMissing;
        public static string Status = "";
        static readonly object gate = new object();

        public static void Reset()
        {
            lock (gate)
            {
                tried = false;
                ok = false;
                pawnMissing = false;
                comp = null;
                Status = "";
            }
        }

        static void Init()
        {
            tried = true;
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string[] dirs = {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"PCBoost\sensors"),
                    Path.Combine(baseDir, "sensors"),
                    baseDir
                };
                string path = null;
                foreach (string d in dirs)
                {
                    string cand = Path.Combine(d, "LibreHardwareMonitorLib.dll");
                    if (File.Exists(cand)) { path = cand; break; }
                }
                if (path == null) { Status = "нет библиотеки"; return; }
                Assembly asm = Assembly.LoadFrom(path);
                Type t = asm.GetType("LibreHardwareMonitor.Hardware.Computer");
                if (t == null) { Status = "ошибка библиотеки"; return; }
                try
                {
                    Type tp = asm.GetType("LibreHardwareMonitor.PawnIo.PawnIo");
                    PropertyInfo pi = tp != null ? tp.GetProperty("IsInstalled") : null;
                    if (pi != null && !(bool)pi.GetValue(null, null)) pawnMissing = true;
                }
                catch { }
                comp = Activator.CreateInstance(t);
                t.GetProperty("IsCpuEnabled").SetValue(comp, true, null);
                t.GetMethod("Open", Type.EmptyTypes).Invoke(comp, null);
                ok = true;
            }
            catch { ok = false; Status = "ошибка библиотеки"; }
        }

        public static double Read()
        {
            lock (gate)
            {
                if (!tried) Init();
                if (!ok) return -1000;
                try
                {
                    double pkg = -1000, core = -1000, any = -1000;
                    IEnumerable hws = (IEnumerable)comp.GetType().GetProperty("Hardware").GetValue(comp, null);
                    foreach (object h in hws)
                    {
                        Type ht = h.GetType();
                        if (ht.GetProperty("HardwareType").GetValue(h, null).ToString() != "Cpu") continue;
                        ht.GetMethod("Update", Type.EmptyTypes).Invoke(h, null);
                        IEnumerable sensors = (IEnumerable)ht.GetProperty("Sensors").GetValue(h, null);
                        foreach (object sn in sensors)
                        {
                            Type st = sn.GetType();
                            if (st.GetProperty("SensorType").GetValue(sn, null).ToString() != "Temperature") continue;
                            object val = st.GetProperty("Value").GetValue(sn, null);
                            if (val == null) continue;
                            double d = Convert.ToDouble(val);
                            if (d <= 0 || d >= 150) continue;
                            string name = Convert.ToString(st.GetProperty("Name").GetValue(sn, null));
                            if (name.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Tctl", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Tdie", StringComparison.OrdinalIgnoreCase) >= 0) pkg = Math.Max(pkg, d);
                            else if (name.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0) core = Math.Max(core, d);
                            else any = Math.Max(any, d);
                        }
                    }
                    double res = pkg > -999 ? pkg : (core > -999 ? core : any);
                    Status = res > -999 ? "" : (pawnMissing ? "нет PawnIO" : "нет данных");
                    return res;
                }
                catch { Status = "ошибка библиотеки"; return -1000; }
            }
        }
    }

    class LineGraph : Control
    {
        public List<int> Data = new List<int>();
        public Color Line = Color.Cyan;
        public Color Grid = Color.Gray;
        const int Max = 60;

        public LineGraph()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void Push(int v)
        {
            Data.Add(Math.Max(0, Math.Min(100, v)));
            if (Data.Count > Max) Data.RemoveAt(0);
            Invalidate();
        }

        Pen penGrid, penLine;
        SolidBrush brFill;
        Color cGrid, cLine;

        Pen GridPen()
        {
            if (penGrid == null || cGrid != Grid) { if (penGrid != null) penGrid.Dispose(); penGrid = new Pen(Grid); cGrid = Grid; }
            return penGrid;
        }

        Pen LinePen()
        {
            if (penLine == null || cLine != Line)
            {
                if (penLine != null) penLine.Dispose();
                if (brFill != null) brFill.Dispose();
                penLine = new Pen(Line, Math.Max(2f, UI.Sc * 2f));
                penLine.LineJoin = LineJoin.Round;
                brFill = new SolidBrush(Color.FromArgb(50, Line));
                cLine = Line;
            }
            return penLine;
        }

        SolidBrush FillBrush() { LinePen(); return brFill; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (penGrid != null) penGrid.Dispose();
                if (penLine != null) penLine.Dispose();
                if (brFill != null) brFill.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            if (Width < 20 || Height < 20) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Pen gp = GridPen();
            for (int k = 0; k <= 4; k++)
                {
                    int y = (int)((Height - 1) * k / 4.0);
                    g.DrawLine(gp, 0, y, Width - 1, y);
                }
            if (Data.Count < 2) return;
            float step = (Width - 1) / (float)(Max - 1);
            PointF[] pts = new PointF[Data.Count];
            for (int i = 0; i < Data.Count; i++)
            {
                float x = (Width - 1) - (Data.Count - 1 - i) * step;
                float y = (Height - 1) - (Height - 1) * Data[i] / 100f;
                pts[i] = new PointF(x, y);
            }
            PointF[] poly = new PointF[pts.Length + 2];
            poly[0] = new PointF(pts[0].X, Height - 1);
            Array.Copy(pts, 0, poly, 1, pts.Length);
            poly[poly.Length - 1] = new PointF(pts[pts.Length - 1].X, Height - 1);
            g.FillPolygon(FillBrush(), poly);
            g.DrawLines(LinePen(), pts);
        }
    }

    class ScrollHost : Panel
    {
        int offset, contentH;
        double pos, target;
        SlimScroll bar;
        volatile bool animRun;
        int pending, animGen;
        Thread animThread;

        [DllImport("dwmapi.dll")]
        static extern int DwmFlush();
        public static readonly List<ScrollHost> All = new List<ScrollHost>();

        [DllImport("user32.dll")]
        static extern IntPtr BeginDeferWindowPos(int n);
        [DllImport("user32.dll")]
        static extern IntPtr DeferWindowPos(IntPtr hdwp, IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")]
        static extern bool EndDeferWindowPos(IntPtr hdwp);

        readonly Stopwatch clock = Stopwatch.StartNew();
        double lastT;

        public ScrollHost()
        {
            All.Add(this);
            DoubleBuffered = true;
            bar = new SlimScroll(this);
            bar.Visible = false;
            Controls.Add(bar);
        }

        readonly Dictionary<Control, int> appl = new Dictionary<Control, int>();

        public bool UseSnapshot;
        public static bool Quiet;
        public void Dirty() { snapDirty = true; MarkDirty(); }
        Bitmap snap;
        bool snapDirty = true, snapMode, snapStale;
        int snapFails, snapEnter;
        readonly List<Control> hiddenKids = new List<Control>();
        readonly HashSet<Control> hooked = new HashSet<Control>();
        System.Windows.Forms.Timer settleTimer, prebuildTimer;

        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr h, int cmd);

        void Hook(Control c)
        {
            if (c == bar || !hooked.Add(c)) return;
            c.Invalidated += delegate {
                if (Quiet) return;
                if (snapMode) snapStale = true;
                else MarkDirty();
            };
            c.ControlAdded += delegate(object o, ControlEventArgs e) {
                Hook(e.Control);
                if (snapMode) snapStale = true; else MarkDirty();
            };
            foreach (Control ch in c.Controls) Hook(ch);
        }

        void MarkDirty()
        {
            if (!UseSnapshot || snapMode) return;
            snapDirty = true;
            if (prebuildTimer == null)
            {
                prebuildTimer = new System.Windows.Forms.Timer();
                prebuildTimer.Interval = 350;
                prebuildTimer.Tick += delegate {
                    prebuildTimer.Stop();
                    if (!UseSnapshot || snapMode || !snapDirty || !IsHandleCreated || !Visible || snapFails >= 3) return;
                    if (MouseButtons != MouseButtons.None || animRun) { prebuildTimer.Start(); return; }
                    MoveChildren(offset, offset, true);
                    BuildSnap(offset);
                };
            }
            prebuildTimer.Stop();
            prebuildTimer.Start();
        }

        static void PaintLabel(Graphics g, Label l, int x, int y)
        {
            int w = l.Width, h = l.Height;
            TextFormatFlags fl = TextFormatFlags.Left | TextFormatFlags.Top;
            if (!l.UseMnemonic) fl |= TextFormatFlags.NoPrefix;
            if (!l.AutoSize) fl |= TextFormatFlags.WordBreak;
            using (Bitmap mask = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
            using (Bitmap res = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics tg = Graphics.FromImage(mask))
                {
                    tg.Clear(Color.Black);
                    TextRenderer.DrawText(tg, l.Text, l.Font, new Rectangle(0, 0, w, h), Color.White, fl);
                }
                System.Drawing.Imaging.BitmapData sd = mask.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                System.Drawing.Imaging.BitmapData dd = res.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                try
                {
                    byte[] src = new byte[Math.Abs(sd.Stride) * h];
                    byte[] dst = new byte[Math.Abs(dd.Stride) * h];
                    Marshal.Copy(sd.Scan0, src, 0, src.Length);
                    Color fc = l.ForeColor;
                    for (int row = 0; row < h; row++)
                        for (int col = 0; col < w; col++)
                        {
                            int si = row * sd.Stride + col * 3;
                            int di = row * dd.Stride + col * 4;
                            int a = (src[si] + src[si + 1] + src[si + 2]) / 3;
                            dst[di] = fc.B; dst[di + 1] = fc.G; dst[di + 2] = fc.R; dst[di + 3] = (byte)a;
                        }
                    Marshal.Copy(dst, 0, dd.Scan0, dst.Length);
                }
                finally { mask.UnlockBits(sd); res.UnlockBits(dd); }
                g.DrawImageUnscaled(res, x, y);
            }
        }

        static void PaintInto(Graphics g, Control c, int x, int y)
        {
            if (!c.Visible || c.Width < 1 || c.Height < 1) return;
            Label l = c as Label;
            if (l != null)
            {
                PaintLabel(g, l, x, y);
                return;
            }
            ISnapPaint snp = c as ISnapPaint;
            if (snp != null)
            {
                snp.SnapPaint(g, x, y);
                return;
            }
            InfoIcon ic = c as InfoIcon;
            if (ic != null)
            {
                ic.PaintTo(g, x, y, false);
                return;
            }
            if (c.GetType() == typeof(Panel))
            {
                foreach (Control ch in c.Controls) PaintInto(g, ch, x + ch.Left, y + ch.Top);
                return;
            }
            using (Bitmap t = new Bitmap(c.Width, c.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
            {
                c.DrawToBitmap(t, new Rectangle(0, 0, c.Width, c.Height));
                g.DrawImageUnscaled(t, x, y);
            }
        }

        bool BuildSnap(int at)
        {
            try
            {
                int w = ClientSize.Width, h = contentH;
                if (w < 10 || h < 10 || h > 12000) { snapFails = 3; return false; }
                Bitmap bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    foreach (Control c in Controls)
                        if (c != bar && c.Visible) PaintInto(g, c, c.Left, c.Top + at);
                }
                if (snap != null) snap.Dispose();
                snap = bmp;
                snapDirty = false;
                return true;
            }
            catch { snapFails++; return false; }
        }

        bool EnterSnap(int prev)
        {
            if (snapMode) return true;
            if (!UseSnapshot || snapFails >= 3 || !IsHandleCreated || !Visible) return false;
            if (contentH < 10 || contentH > 12000) return false;
            MoveChildren(prev, prev, true);
            if (snap == null || snapDirty || snap.Width != ClientSize.Width || snap.Height != contentH)
                if (!BuildSnap(prev)) return false;
            snapEnter = prev;
            hiddenKids.Clear();
            foreach (Control c in Controls)
                if (c != bar && c.Visible && c.IsHandleCreated) { hiddenKids.Add(c); ShowWindow(c.Handle, 0); }
            snapMode = true;
            return true;
        }

        void ExitSnap(bool move)
        {
            if (!snapMode) return;
            snapMode = false;
            if (settleTimer != null) settleTimer.Stop();
            if (move) MoveChildren(snapEnter, offset, false);
            foreach (Control c in hiddenKids)
                if (!c.IsDisposed && c.IsHandleCreated && c.Parent == this) ShowWindow(c.Handle, 8);
            hiddenKids.Clear();
            Invalidate(true);
            if (snapStale) { snapStale = false; MarkDirty(); }
        }

        void TouchSettle()
        {
            if (settleTimer == null)
            {
                settleTimer = new System.Windows.Forms.Timer();
                settleTimer.Interval = 170;
                settleTimer.Tick += delegate {
                    settleTimer.Stop();
                    if (animRun) { settleTimer.Start(); return; }
                    ExitSnap(true);
                };
            }
            settleTimer.Stop();
            settleTimer.Start();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (snapMode && snap != null)
            {
                int w = Math.Min(snap.Width, ClientSize.Width);
                int h = Math.Min(ClientSize.Height, snap.Height - offset);
                if (h > 0) e.Graphics.DrawImage(snap, new Rectangle(0, 0, w, h), 0, offset, w, h, GraphicsUnit.Pixel);
            }
        }

        protected override void OnControlAdded(ControlEventArgs e)
        {
            base.OnControlAdded(e);
            if (e.Control == bar) return;
            if (snapMode) ExitSnap(true);
            Hook(e.Control);
            MarkDirty();
        }

        protected override void OnControlRemoved(ControlEventArgs e)
        {
            base.OnControlRemoved(e);
            if (e.Control == bar) return;
            if (snapMode) ExitSnap(false);
            hooked.Remove(e.Control);
            appl.Remove(e.Control);
            MarkDirty();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) MarkDirty();
        }

        public static void Warm(Control c)
        {
            try { if (!c.IsHandleCreated) { IntPtr h = c.Handle; } } catch { }
            GradientPanel gp = c as GradientPanel;
            if (gp != null) gp.Prewarm();
            foreach (Control ch in c.Controls) Warm(ch);
        }

        public int Offset { get { return offset; } }
        public int ContentHeight { get { return contentH; } }
        public int MaxOffset { get { return Math.Max(0, contentH - ClientSize.Height); } }
        public bool CanScroll { get { return MaxOffset > 0; } }

        public new Point AutoScrollPosition
        {
            get { return new Point(0, -offset); }
            set { SetOffset(Math.Abs(value.Y)); }
        }

        public new Size AutoScrollMinSize
        {
            get { return new Size(0, contentH); }
            set
            {
                contentH = value.Height;
                if (snapMode) ExitSnap(false);
                appl.Clear();
                MarkDirty();
                Clamp();
                UpdateBar();
            }
        }

        void Clamp()
        {
            int max = MaxOffset;
            if (target > max) target = max;
            if (pos > max) pos = max;
            if (offset > max) Apply(max);
        }

        public void SetOffset(int v)
        {
            v = Math.Max(0, Math.Min(MaxOffset, v));
            pos = v;
            target = v;
            animRun = false;
            Apply(v);
        }

        void Apply(int v)
        {
            v = Math.Max(0, Math.Min(MaxOffset, v));
            if (v != offset)
            {
                int prev = offset;
                offset = v;
                if (UseSnapshot && (snapMode || EnterSnap(prev)))
                {
                    TouchSettle();
                    Invalidate();
                }
                else MoveChildren(prev, v, false);
            }
            bar.Invalidate();
        }

        void MoveChildren(int prev, int now, bool force)
        {
            int viewH = ClientSize.Height;
            int margin = viewH;
            List<Control> mv = new List<Control>();
            List<int> ys = new List<int>();
            foreach (Control c in Controls)
            {
                if (c == bar) continue;
                int ap;
                if (!appl.TryGetValue(c, out ap)) { ap = prev; appl[c] = ap; }
                if (ap == now) continue;
                int trueTop = c.Top + ap - now;
                bool nearNew = trueTop + c.Height > -margin && trueTop < viewH + margin;
                bool staleVisible = c.Top + c.Height > 0 && c.Top < viewH;
                if (force || nearNew || staleVisible)
                {
                    mv.Add(c);
                    ys.Add(trueTop);
                    appl[c] = now;
                }
            }
            if (mv.Count == 0) return;
            bool ok = IsHandleCreated;
            if (ok) foreach (Control c in mv) if (!c.IsHandleCreated) { ok = false; break; }
            if (ok)
            {
                IntPtr h = BeginDeferWindowPos(mv.Count);
                if (h != IntPtr.Zero)
                {
                    bool all = true;
                    for (int i2 = 0; i2 < mv.Count; i2++)
                    {
                        h = DeferWindowPos(h, mv[i2].Handle, IntPtr.Zero, mv[i2].Left, ys[i2], 0, 0, 0x0001 | 0x0004 | 0x0010);
                        if (h == IntPtr.Zero) { all = false; break; }
                    }
                    if (all) { EndDeferWindowPos(h); return; }
                }
            }
            SuspendLayout();
            for (int i2 = 0; i2 < mv.Count; i2++) mv[i2].Top = ys[i2];
            ResumeLayout(false);
        }

        public void KeyScroll(int vk)
        {
            double page = ClientSize.Height * 0.9;
            double t = target;
            if (vk == 0x21) t -= page;
            else if (vk == 0x22) t += page;
            else if (vk == 0x24) t = 0;
            else if (vk == 0x23) t = MaxOffset;
            target = Math.Max(0, Math.Min(MaxOffset, t));
            if (!animRun) StartAnim();
        }

        public void WheelBy(int delta)
        {
            if (delta > 360) delta = 360;
            if (delta < -360) delta = -360;
            double t = target - delta * UI.D(90) / 120.0;
            double reach = ClientSize.Height * 1.2;
            t = Math.Max(pos - reach, Math.Min(pos + reach, t));
            target = Math.Max(0, Math.Min(MaxOffset, t));
            if (!animRun) StartAnim();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x02000000;
                return cp;
            }
        }

        void StartAnim()
        {
            animRun = true;
            int gen = Interlocked.Increment(ref animGen);
            Interlocked.Exchange(ref pending, 0);
            lastT = clock.Elapsed.TotalMilliseconds;
            animThread = new Thread(delegate() { AnimLoop(gen); });
            animThread.IsBackground = true;
            animThread.Start();
        }

        void AnimLoop(int gen)
        {
            Stopwatch w = new Stopwatch();
            while (animRun && gen == animGen)
            {
                w.Reset();
                w.Start();
                try { DwmFlush(); } catch { Thread.Sleep(8); }
                if (w.ElapsedMilliseconds < 3) Thread.Sleep(8);
                if (!animRun || gen != animGen) break;
                if (Interlocked.Exchange(ref pending, 1) == 1) continue;
                try
                {
                    BeginInvoke(new MethodInvoker(delegate {
                        Interlocked.Exchange(ref pending, 0);
                        if (animRun && gen == animGen) AnimTick();
                    }));
                }
                catch { break; }
            }
            if (gen == animGen) animRun = false;
        }

        void AnimTick()
        {
            double now = clock.Elapsed.TotalMilliseconds;
            double dt = Math.Max(1, Math.Min(60, now - lastT));
            lastT = now;
            double diff = target - pos;
            if (Math.Abs(diff) < 0.5)
            {
                pos = target;
                Apply((int)Math.Round(pos));
                animRun = false;
                return;
            }
            pos += diff * (1 - Math.Exp(-dt / 70.0));
            Apply((int)Math.Round(pos));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                All.Remove(this);
                animRun = false;
                if (snap != null) snap.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (snapMode) ExitSnap(true);
            MarkDirty();
            Clamp();
            UpdateBar();
        }

        void UpdateBar()
        {
            if (bar == null) return;
            bool show = MaxOffset > 0;
            bar.Visible = show;
            if (show)
            {
                bar.SetBounds(ClientSize.Width - UI.D(14), UI.D(2), UI.D(12), Math.Max(UI.D(20), ClientSize.Height - UI.D(4)));
                bar.BringToFront();
                bar.Invalidate();
            }
        }
    }

    class SlimScroll : Control
    {
        ScrollHost host;
        bool hover, drag;
        int dragY, dragOff;

        public SlimScroll(ScrollHost h)
        {
            host = h;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
        }

        Rectangle Thumb()
        {
            int trackH = Math.Max(1, Height);
            int view = host.ClientSize.Height;
            int content = Math.Max(host.ContentHeight, 1);
            int th = Math.Max(UI.D(36), (int)((long)trackH * view / content));
            th = Math.Min(th, trackH);
            int max = host.MaxOffset;
            int ty = max > 0 ? (int)((long)(trackH - th) * host.Offset / max) : 0;
            int w = (hover || drag) ? UI.D(8) : UI.D(5);
            return new Rectangle(Width - w - UI.D(2), ty, w, th);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Rectangle t = Thumb();
            if (t.Width < 2 || t.Height < 2) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int alpha = (hover || drag) ? 210 : 120;
            using (GraphicsPath gp = UI.Round(t, t.Width))
            using (SolidBrush br = new SolidBrush(Color.FromArgb(alpha, Theme.C(9))))
                e.Graphics.FillPath(br, gp);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Rectangle t = Thumb();
            if (e.Y >= t.Top && e.Y <= t.Bottom)
            {
                drag = true; dragY = e.Y; dragOff = host.Offset; Capture = true; Invalidate();
            }
            else
            {
                int page = host.ClientSize.Height * 9 / 10;
                host.SetOffset(host.Offset + (e.Y < t.Top ? -page : page));
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!drag) return;
            int range = Height - Thumb().Height;
            if (range > 0) host.SetOffset(dragOff + (int)((long)(e.Y - dragY) * host.MaxOffset / range));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            drag = false; Capture = false; Invalidate();
        }
    }

    class WheelFilter : IMessageFilter
    {
        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg == 0x0100)
            {
                int vk = (int)(long)m.WParam;
                if (vk != 0x21 && vk != 0x22 && vk != 0x23 && vk != 0x24) return false;
                try
                {
                    Control fc = Form.ActiveForm != null ? Form.ActiveForm.ActiveControl : null;
                    if (fc is TextBoxBase || fc is ComboBox || fc is ListView || fc is ListBox) return false;
                    Point kp = Cursor.Position;
                    for (int i = 0; i < ScrollHost.All.Count; i++)
                    {
                        ScrollHost h = ScrollHost.All[i];
                        if (!h.IsHandleCreated || !h.Visible || !h.CanScroll) continue;
                        Control area = h.Parent != null ? h.Parent : (Control)h;
                        if (!area.RectangleToScreen(area.ClientRectangle).Contains(kp)) continue;
                        h.KeyScroll(vk);
                        return true;
                    }
                }
                catch { }
                return false;
            }
            if (m.Msg != 0x020A) return false;
            try
            {
                int delta = unchecked((short)((long)m.WParam >> 16));
                if (delta == 0) return false;
                Point pt = Cursor.Position;
                ScrollHost best = null;
                for (int pass = 0; pass < 2 && best == null; pass++)
                {
                    for (int i = 0; i < ScrollHost.All.Count; i++)
                    {
                        ScrollHost h = ScrollHost.All[i];
                        if (!h.IsHandleCreated || !h.Visible || !h.CanScroll) continue;
                        Form f = h.FindForm();
                        if (f == null || !f.Enabled || f.WindowState == FormWindowState.Minimized) continue;
                        Control area = pass == 0 ? (Control)h : (h.Parent != null ? h.Parent : (Control)h);
                        if (area.RectangleToScreen(area.ClientRectangle).Contains(pt)) { best = h; break; }
                    }
                }
                if (best != null)
                {
                    best.WheelBy(delta);
                    return true;
                }
            }
            catch { }
            return false;
        }
    }



    class Pill : LocLabel
    {
        public Pill()
        {
            AutoSize = false;
            BackColor = Color.Transparent;
            Height = UI.D(36);
        }

        void Fit()
        {
            Size sz = TextRenderer.MeasureText(base.Text, Font);
            Width = sz.Width + UI.D(52);
            Height = Math.Max(UI.D(34), sz.Height + UI.D(16));
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Fit();
            Invalidate();
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            Fit();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            if (r.Width < 10 || r.Height < 10) return;
            using (GraphicsPath gp = UI.Round(r, r.Height))
            using (SolidBrush br = new SolidBrush(Theme.C(4)))
            using (Pen pen = new Pen(Theme.C(10)))
            {
                g.FillPath(br, gp);
                g.DrawPath(pen, gp);
            }
            int d = UI.D(8);
            using (SolidBrush ab = new SolidBrush(Theme.C(7)))
                g.FillEllipse(ab, UI.D(16), (Height - d) / 2, d, d);
            Rectangle tr = new Rectangle(UI.D(32), 0, Width - UI.D(40), Height);
            TextRenderer.DrawText(g, base.Text, Font, tr, ForeColor, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }
    }

    class OverlayForm : Form
    {
        List<string[]> rows = new List<string[]>();
        float[] graph, ftAvg, ftMax;
        Font fLabel, fValue, fSmall;
        int labelW, valueW, lineH, graphH, contentW;
        bool bg = true, regionBg = true;
        float scale = 1f;
        static readonly Color Key = Color.FromArgb(255, 1, 2, 3);

        public OverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            ApplyStyle(1f, 0.88, true);
        }

        bool styled;

        public void ApplyStyle(float sc, double op, bool withBg)
        {
            if (fLabel == null || sc != scale)
            {
                scale = sc;
                Font a = fLabel, b = fValue, c = fSmall;
                fSmall = new Font("Consolas", 7.5f * sc, FontStyle.Regular);
                fLabel = new Font("Consolas", 10f * sc, FontStyle.Bold);
                fValue = new Font("Consolas", 10.5f * sc, FontStyle.Regular);
                if (a != null) a.Dispose();
                if (b != null) b.Dispose();
                if (c != null) c.Dispose();
            }
            if (Math.Abs(Opacity - op) > 0.001) Opacity = op;
            if (!styled || withBg != bg)
            {
                bg = withBg;
                BackColor = bg ? Color.FromArgb(255, 16, 18, 19) : Key;
                TransparencyKey = bg ? Color.Empty : Key;
                styled = true;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x08000000;
                return cp;
            }
        }

        public void SetRows(List<string[]> r, float[] g, float[] fa, float[] fm)
        {
            rows = r;
            graph = g;
            ftAvg = fa;
            ftMax = fm;
            TextFormatFlags f = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            labelW = 0; valueW = 0;
            foreach (string[] row in rows)
            {
                labelW = Math.Max(labelW, TextRenderer.MeasureText(row[0], fLabel, Size.Empty, f).Width);
                valueW = Math.Max(valueW, TextRenderer.MeasureText(row[1], fValue, Size.Empty, f).Width);
            }
            if (!bg) valueW += UI.D(4);
            lineH = TextRenderer.MeasureText("Ag", fValue, Size.Empty, f).Height + UI.D(4);
            int pad = bg ? UI.D(12) : UI.D(4);
            int textW = labelW + UI.D(12) + valueW;
            contentW = (graph != null || ftMax != null) ? Math.Max(textW, (int)(UI.D(290) * scale)) : textW;
            graphH = (graph != null || ftMax != null) ? (int)(UI.D(92) * scale) : 0;
            int h = pad * 2 + Math.Max(1, rows.Count) * lineH - UI.D(4) + (graph != null ? UI.D(8) + graphH : 0) + (ftMax != null ? UI.D(8) + graphH : 0);
            Size sz = new Size(pad * 2 + contentW, h);
            if (sz != Size || regionBg != bg)
            {
                Size = sz;
                Region old = Region;
                if (bg)
                {
                    using (GraphicsPath gp = UI.Round(new Rectangle(0, 0, Width, Height), UI.D(14)))
                        Region = new Region(gp);
                }
                else Region = null;
                if (old != null) old.Dispose();
                regionBg = bg;
            }
            Invalidate();
            Update();
        }

        void Txt(Graphics g, string text, Font font, int x, int y, Color c)
        {
            if (bg)
            {
                TextRenderer.DrawText(g, text, font, new Point(x, y), c, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.Left);
                return;
            }
            using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
            {
                sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
                using (SolidBrush sh = new SolidBrush(Color.FromArgb(255, 0, 0, 0)))
                {
                    g.DrawString(text, font, sh, x + 1, y + 1, sf);
                    g.DrawString(text, font, sh, x + 1, y, sf);
                }
                using (SolidBrush br = new SolidBrush(c))
                    g.DrawString(text, font, br, x, y, sf);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            int pad = bg ? UI.D(12) : UI.D(4);
            if (bg)
            {
                using (Pen pen = new Pen(Color.FromArgb(255, 46, 51, 52)))
                    g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            }
            else g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.SingleBitPerPixelGridFit;
            int y = pad;
            foreach (string[] row in rows)
            {
                Color vc = row[2] == "2" ? Color.FromArgb(255, 229, 72, 77) : (row[2] == "1" ? Color.FromArgb(255, 245, 197, 66) : Color.FromArgb(255, 231, 231, 226));
                Txt(g, row[0], fLabel, pad, y, Color.FromArgb(255, 32, 184, 205));
                Txt(g, row[1], fValue, pad + labelW + UI.D(12), y, vc);
                y += lineH;
            }
            int gy0 = y + UI.D(4);
            if (graph != null)
            {
                Rectangle gr = new Rectangle(pad, gy0, contentW, graphH);
                DrawFps(g, gr);
                gy0 = gr.Bottom + UI.D(8);
            }
            if (ftMax != null)
            {
                Rectangle gr2 = new Rectangle(pad, gy0, contentW, graphH);
                DrawFt(g, gr2);
            }
        }

        void Caption(Graphics g, Rectangle pr, string t)
        {
            int w = TextRenderer.MeasureText(t, fSmall, Size.Empty, TextFormatFlags.NoPadding).Width;
            Txt(g, t, fSmall, pr.Right - w - UI.D(3), pr.Y + UI.D(1), Color.FromArgb(255, 150, 156, 158));
        }

        void DrawFps(Graphics g, Rectangle gr)
        {
                using (SolidBrush fb = new SolidBrush(bg ? Color.FromArgb(255, 26, 29, 30) : Color.FromArgb(255, 14, 14, 14)))
                    g.FillRectangle(fb, gr);

                float peak = 0f;
                foreach (float v in graph) if (v > peak) peak = v;
                float mx = NiceMax(peak);
                int axisW = TextRenderer.MeasureText("0000", fSmall, Size.Empty, TextFormatFlags.NoPadding).Width + UI.D(4);
                Rectangle pr = new Rectangle(gr.X + axisW, gr.Y + UI.D(3), gr.Width - axisW - UI.D(4), gr.Height - UI.D(6));
                g.SmoothingMode = SmoothingMode.None;

                float y30 = GY(pr, 30f, mx), y45 = GY(pr, 45f, mx);
                using (SolidBrush red = new SolidBrush(Color.FromArgb(46, 229, 72, 77)))
                    g.FillRectangle(red, pr.X, y30, pr.Width, pr.Bottom - y30);
                if (mx > 45f)
                    using (SolidBrush yel = new SolidBrush(Color.FromArgb(38, 245, 197, 66)))
                        g.FillRectangle(yel, pr.X, y45, pr.Width, y30 - y45);

                using (Pen gp2 = new Pen(Color.FromArgb(70, 255, 255, 255)))
                {
                    gp2.DashStyle = DashStyle.Dot;
                    for (int k = 1; k <= 4; k++)
                    {
                        float val = mx * k / 4f;
                        float gy = GY(pr, val, mx);
                        g.DrawLine(gp2, pr.X, gy, pr.Right, gy);
                        string lab = Math.Round(val).ToString();
                        int lw = TextRenderer.MeasureText(lab, fSmall, Size.Empty, TextFormatFlags.NoPadding).Width;
                        Txt(g, lab, fSmall, gr.X + axisW - lw - UI.D(3), (int)gy - UI.D(5), Color.FromArgb(255, 150, 156, 158));
                    }
                }

                if (graph.Length >= 2)
                {
                    float step = (pr.Width - 1) / 59f;
                    float x0 = pr.Right - 1 - (graph.Length - 1) * step;
                    PointF[] pts = new PointF[graph.Length];
                    for (int i = 0; i < graph.Length; i++) pts[i] = new PointF(x0 + i * step, GY(pr, graph[i], mx));
                    g.SmoothingMode = bg ? SmoothingMode.AntiAlias : SmoothingMode.None;
                    PointF[] area = new PointF[graph.Length + 2];
                    Array.Copy(pts, area, pts.Length);
                    area[pts.Length] = new PointF(pts[pts.Length - 1].X, pr.Bottom);
                    area[pts.Length + 1] = new PointF(pts[0].X, pr.Bottom);
                    using (SolidBrush ab = new SolidBrush(Color.FromArgb(55, 32, 184, 205)))
                        g.FillPolygon(ab, area);
                    using (Pen lp = new Pen(Color.FromArgb(255, 32, 184, 205), bg ? 1.6f : 2f))
                        g.DrawLines(lp, pts);
                }
                Caption(g, pr, "FPS");
                g.SmoothingMode = SmoothingMode.None;
                using (Pen bp = new Pen(Color.FromArgb(255, 60, 66, 68)))
                    g.DrawRectangle(bp, gr.X, gr.Y, gr.Width - 1, gr.Height - 1);
        }

        void DrawFt(Graphics g, Rectangle gr)
        {
            using (SolidBrush fb = new SolidBrush(bg ? Color.FromArgb(255, 26, 29, 30) : Color.FromArgb(255, 14, 14, 14)))
                g.FillRectangle(fb, gr);
            float peak = 0f;
            foreach (float v in ftMax) if (v > peak) peak = v;
            float mx = NiceMs(peak);
            int axisW = TextRenderer.MeasureText("0000", fSmall, Size.Empty, TextFormatFlags.NoPadding).Width + UI.D(4);
            Rectangle pr = new Rectangle(gr.X + axisW, gr.Y + UI.D(3), gr.Width - axisW - UI.D(4), gr.Height - UI.D(6));
            g.SmoothingMode = SmoothingMode.None;

            float y50 = GY(pr, 50f, mx), y25 = GY(pr, 25f, mx);
            if (mx > 50f)
                using (SolidBrush red = new SolidBrush(Color.FromArgb(46, 229, 72, 77)))
                    g.FillRectangle(red, pr.X, pr.Y, pr.Width, y50 - pr.Y);
            if (mx > 25f)
                using (SolidBrush yel = new SolidBrush(Color.FromArgb(38, 245, 197, 66)))
                    g.FillRectangle(yel, pr.X, Math.Min(y25, y50), pr.Width, Math.Abs(y25 - y50));

            using (Pen gp2 = new Pen(Color.FromArgb(70, 255, 255, 255)))
            {
                gp2.DashStyle = DashStyle.Dot;
                for (int k = 1; k <= 4; k++)
                {
                    float val = mx * k / 4f;
                    float gy = GY(pr, val, mx);
                    g.DrawLine(gp2, pr.X, gy, pr.Right, gy);
                    string lab = Math.Round(val).ToString();
                    int lw = TextRenderer.MeasureText(lab, fSmall, Size.Empty, TextFormatFlags.NoPadding).Width;
                    Txt(g, lab, fSmall, gr.X + axisW - lw - UI.D(3), (int)gy - UI.D(5), Color.FromArgb(255, 150, 156, 158));
                }
            }

            float step = (pr.Width - 1) / 59f;
            float x0 = pr.Right - 1 - (ftMax.Length - 1) * step;
            int bw = Math.Max(1, (int)Math.Round(step) - 1);
            for (int i = 0; i < ftMax.Length; i++)
            {
                float top = GY(pr, ftMax[i], mx);
                Color c = ftMax[i] > 50f ? Color.FromArgb(200, 229, 72, 77) : (ftMax[i] > 25f ? Color.FromArgb(190, 245, 197, 66) : Color.FromArgb(120, 32, 184, 205));
                using (SolidBrush bb = new SolidBrush(c))
                    g.FillRectangle(bb, x0 + i * step, top, bw, pr.Bottom - top);
            }
            if (ftAvg != null && ftAvg.Length >= 2)
            {
                PointF[] pts = new PointF[ftAvg.Length];
                float xa = pr.Right - 1 - (ftAvg.Length - 1) * step;
                for (int i = 0; i < ftAvg.Length; i++) pts[i] = new PointF(xa + i * step, GY(pr, ftAvg[i], mx));
                g.SmoothingMode = bg ? SmoothingMode.AntiAlias : SmoothingMode.None;
                using (Pen lp = new Pen(Color.FromArgb(255, 231, 231, 226), bg ? 1.4f : 1f))
                    g.DrawLines(lp, pts);
            }
            Caption(g, pr, Loc.T(" мс").Trim());
            g.SmoothingMode = SmoothingMode.None;
            using (Pen bp = new Pen(Color.FromArgb(255, 60, 66, 68)))
                g.DrawRectangle(bp, gr.X, gr.Y, gr.Width - 1, gr.Height - 1);
        }

        static float NiceMs(float peak)
        {
            float[] steps = { 40f, 60f, 100f, 200f, 400f, 1000f };
            float need = peak * 1.05f;
            foreach (float st in steps) if (st >= need) return st;
            return 1000f;
        }

        static float GY(Rectangle pr, float v, float mx)
        {
            return pr.Bottom - Math.Min(v, mx) / mx * pr.Height;
        }

        static float NiceMax(float peak)
        {
            float[] steps = { 60f, 90f, 120f, 144f, 165f, 200f, 240f, 300f, 360f, 480f, 600f, 1000f };
            float need = peak * 1.05f;
            foreach (float st in steps) if (st >= need) return st;
            return (float)Math.Ceiling(need / 100f) * 100f;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { fLabel.Dispose(); fValue.Dispose(); fSmall.Dispose(); }
            base.Dispose(disposing);
        }
    }


    class PidFrames
    {
        public long Last;
        public int Count;
        public List<float> Ms = new List<float>();
    }

    class FrameStats
    {
        public int Pid;
        public List<float> Ms = new List<float>();
        public List<float> Sec = new List<float>();
        public List<float> SecAvg = new List<float>();
        public List<float> SecMax = new List<float>();
        public List<int> SecStut = new List<int>();
        double totSum;
        long totCnt;

        public FrameStats(int pid) { Pid = pid; }

        public int Stutters60()
        {
            int n = Math.Min(60, SecStut.Count), t = 0;
            for (int i = SecStut.Count - n; i < SecStut.Count; i++) t += SecStut[i];
            return t;
        }

        public float Max60()
        {
            int n = Math.Min(60, SecMax.Count);
            float m = 0;
            for (int i = SecMax.Count - n; i < SecMax.Count; i++) if (SecMax[i] > m) m = SecMax[i];
            return m;
        }

        static float[] Tail(List<float> l)
        {
            int n = Math.Min(60, l.Count);
            float[] r = new float[n];
            for (int i = 0; i < n; i++) r[i] = l[l.Count - n + i];
            return r;
        }

        public float[] GraphAvg() { return Tail(SecAvg); }
        public float[] GraphMax() { return Tail(SecMax); }

        public void Add(List<float> ms, double fps)
        {
            double baseMs = totCnt >= 30 ? totSum / totCnt : 0;
            double thr = Math.Max(baseMs * 2, 25);
            double sum = 0;
            float mx = 0;
            int st = 0;
            for (int i = 0; i < ms.Count; i++)
            {
                sum += ms[i];
                if (ms[i] > mx) mx = ms[i];
                if (ms[i] > thr) st++;
            }
            totSum += sum; totCnt += ms.Count;
            float avgMs = ms.Count > 0 ? (float)(sum / ms.Count) : (float)(1000.0 / fps);
            SecAvg.Add(avgMs);
            SecMax.Add(mx > 0 ? mx : avgMs);
            SecStut.Add(st);
            if (SecAvg.Count > 300) { SecAvg.RemoveAt(0); SecMax.RemoveAt(0); SecStut.RemoveAt(0); }
            Ms.AddRange(ms);
            if (Ms.Count > 36000) Ms.RemoveRange(0, 12000);
            Sec.Add((float)fps);
            if (Sec.Count > 300) Sec.RemoveAt(0);
        }

        public double Avg()
        {
            if (Ms.Count < 5) return -1;
            double sum = 0;
            for (int i = 0; i < Ms.Count; i++) sum += Ms[i];
            return 1000.0 / (sum / Ms.Count);
        }

        public double Min()
        {
            if (Sec.Count == 0) return -1;
            float m = float.MaxValue;
            for (int i = 0; i < Sec.Count; i++) if (Sec[i] < m) m = Sec[i];
            return m;
        }

        public double Low1()
        {
            if (Ms.Count < 100) return -1;
            float[] a = Ms.ToArray();
            Array.Sort(a);
            int n = Math.Max(1, a.Length / 100);
            double sum = 0;
            for (int i = a.Length - n; i < a.Length; i++) sum += a[i];
            return 1000.0 / (sum / n);
        }

        public float[] Graph()
        {
            int n = Math.Min(60, Sec.Count);
            float[] r = new float[n];
            for (int i = 0; i < n; i++) r[i] = Sec[Sec.Count - n + i];
            return r;
        }
    }

    static class NetMon
    {
        public static double Down, Up;
        static long lastRx, lastTx;
        static DateTime lastAt = DateTime.MinValue;

        public static void Reset() { lastAt = DateTime.MinValue; Down = 0; Up = 0; }

        public static void Sample()
        {
            try
            {
                long rx = 0, tx = 0;
                foreach (System.Net.NetworkInformation.NetworkInterface ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                    System.Net.NetworkInformation.IPv4InterfaceStatistics st = ni.GetIPv4Statistics();
                    rx += st.BytesReceived;
                    tx += st.BytesSent;
                }
                DateTime now = DateTime.UtcNow;
                if (lastAt != DateTime.MinValue)
                {
                    double secs = (now - lastAt).TotalSeconds;
                    if (secs > 0.2)
                    {
                        Down = Math.Max(0, (rx - lastRx) / secs);
                        Up = Math.Max(0, (tx - lastTx) / secs);
                    }
                }
                lastRx = rx; lastTx = tx; lastAt = now;
            }
            catch { }
        }

        public static string Fmt(double bps)
        {
            if (bps >= 1048576) return (bps / 1048576.0).ToString("0.0") + " МБ/с";
            return (bps / 1024.0).ToString("0") + " КБ/с";
        }
    }

    static class FpsMon
    {
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern uint StartTrace(out ulong handle, string name, IntPtr props);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern uint ControlTrace(ulong handle, string name, IntPtr props, uint code);
        [DllImport("advapi32.dll")]
        static extern uint EnableTraceEx2(ulong handle, ref Guid provider, uint code, byte level, ulong any, ulong all, uint timeout, IntPtr ep);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern ulong OpenTrace(IntPtr logfile);
        [DllImport("advapi32.dll")]
        static extern uint ProcessTrace(ulong[] handles, uint count, IntPtr start, IntPtr end);
        [DllImport("advapi32.dll")]
        static extern uint CloseTrace(ulong handle);

        delegate void EventRecordCb(IntPtr rec);

        [StructLayout(LayoutKind.Sequential)]
        struct LogFile
        {
            public IntPtr LogFileName;
            public IntPtr LoggerName;
            public long CurrentTime;
            public uint BuffersRead;
            public uint ProcessTraceMode;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 88)]
            public byte[] CurrentEvent;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 280)]
            public byte[] LogfileHeader;
            public IntPtr BufferCallback;
            public uint BufferSize;
            public uint Filled;
            public uint EventsLost;
            public IntPtr EventCallback;
            public uint IsKernelTrace;
            public IntPtr Context;
        }

        const string SessionName = "PCBoostFps";
        const int PropSize = 120;
        static readonly object sync = new object();
        static readonly object cntLock = new object();
        static Dictionary<int, PidFrames> counts = new Dictionary<int, PidFrames>();
        static volatile bool running;
        public static volatile bool Desired;
        public static volatile string LastError = "";
        public static bool IsRunning { get { return running; } }
        static ulong session, trace;
        static IntPtr props, logPtr, namePtr;
        static EventRecordCb cb;
        static Thread th;

        static IntPtr MakeProps()
        {
            int total = PropSize + 4096;
            IntPtr p = Marshal.AllocHGlobal(total);
            for (int i = 0; i < total; i += 8) Marshal.WriteInt64(p, i, 0);
            Marshal.WriteInt32(p, 0, total);
            Marshal.WriteInt32(p, 40, 1);
            Marshal.WriteInt32(p, 44, 0x00020000);
            Marshal.WriteInt32(p, 64, 0x100);
            Marshal.WriteInt32(p, 68, 1);
            Marshal.WriteInt32(p, 116, PropSize);
            return p;
        }

        static void OnEvent(IntPtr rec)
        {
            try
            {
                if (Marshal.ReadInt16(rec, 40) != 43) return;
                int pid = Marshal.ReadInt32(rec, 12);
                long ts = Marshal.ReadInt64(rec, 16);
                lock (cntLock)
                {
                    PidFrames pf;
                    if (!counts.TryGetValue(pid, out pf)) { pf = new PidFrames(); counts[pid] = pf; }
                    pf.Count++;
                    if (pf.Last != 0)
                    {
                        double ms = (ts - pf.Last) * 1000.0 / Stopwatch.Frequency;
                        if (ms > 0 && ms < 1000) pf.Ms.Add((float)ms);
                    }
                    pf.Last = ts;
                    Queue<long> rq;
                    if (!recent.TryGetValue(pid, out rq)) { rq = new Queue<long>(); recent[pid] = rq; }
                    rq.Enqueue(ts);
                    while (rq.Count > 0 && ts - rq.Peek() > Stopwatch.Frequency * 2) rq.Dequeue();
                }
            }
            catch { }
        }

        static void Cleanup()
        {
            bool alive = th != null && th.IsAlive;
            if (!alive)
            {
                if (props != IntPtr.Zero) { Marshal.FreeHGlobal(props); props = IntPtr.Zero; }
                if (logPtr != IntPtr.Zero) { Marshal.FreeHGlobal(logPtr); logPtr = IntPtr.Zero; }
                if (namePtr != IntPtr.Zero) { Marshal.FreeHGlobal(namePtr); namePtr = IntPtr.Zero; }
            }
            th = null;
        }

        public static bool Start(out string err)
        {
            lock (sync)
            {
                err = "";
                if (running) return true;
                try
                {
                    props = MakeProps();
                    uint r = StartTrace(out session, SessionName, props);
                    if (r == 183)
                    {
                        IntPtr p2 = MakeProps();
                        ControlTrace(0, SessionName, p2, 1);
                        Marshal.FreeHGlobal(p2);
                        Marshal.FreeHGlobal(props);
                        props = MakeProps();
                        r = StartTrace(out session, SessionName, props);
                    }
                    if (r != 0) { err = "StartTrace " + r.ToString(); Cleanup(); return false; }
                    Guid g = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
                    r = EnableTraceEx2(session, ref g, 1, 1, ulong.MaxValue, 0, 0, IntPtr.Zero);
                    if (r != 0)
                    {
                        err = "EnableTrace " + r.ToString();
                        ControlTrace(session, null, props, 1);
                        Cleanup();
                        return false;
                    }
                    cb = new EventRecordCb(OnEvent);
                    namePtr = Marshal.StringToHGlobalUni(SessionName);
                    LogFile lf = new LogFile();
                    lf.CurrentEvent = new byte[88];
                    lf.LogfileHeader = new byte[280];
                    lf.LoggerName = namePtr;
                    lf.ProcessTraceMode = 0x10000100;
                    lf.EventCallback = Marshal.GetFunctionPointerForDelegate(cb);
                    logPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(LogFile)));
                    Marshal.StructureToPtr(lf, logPtr, false);
                    trace = OpenTrace(logPtr);
                    if (trace == ulong.MaxValue || trace == 0xFFFFFFFFUL)
                    {
                        err = "OpenTrace " + Marshal.GetLastWin32Error().ToString();
                        ControlTrace(session, null, props, 1);
                        Cleanup();
                        return false;
                    }
                    lock (cntLock) { counts.Clear(); }
                    th = new Thread(delegate() {
                        try { ProcessTrace(new ulong[] { trace }, 1, IntPtr.Zero, IntPtr.Zero); } catch { }
                    });
                    th.IsBackground = true;
                    th.Start();
                    running = true;
                    return true;
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                    try { Cleanup(); } catch { }
                    return false;
                }
            }
        }

        public static void Stop()
        {
            lock (sync)
            {
                if (!running) return;
                running = false;
                try { ControlTrace(session, null, props, 1); } catch { }
                try { if (th != null) th.Join(3000); } catch { }
                try { CloseTrace(trace); } catch { }
                try { Cleanup(); } catch { }
                lock (cntLock) { counts.Clear(); }
            }
        }

        public static void Sync()
        {
            lock (sync)
            {
                if (Desired && !running)
                {
                    string e;
                    if (!Start(out e)) LastError = e;
                }
                else if (!Desired && running) Stop();
            }
        }

        static readonly Dictionary<int, Queue<long>> recent = new Dictionary<int, Queue<long>>();

        public static double RecentFps(int pid)
        {
            lock (cntLock)
            {
                Queue<long> q;
                if (!recent.TryGetValue(pid, out q) || q.Count < 4) return -1;
                long last = 0;
                foreach (long t in q) last = t;
                if (Stopwatch.GetTimestamp() - last > Stopwatch.Frequency * 3 / 2) return -1;
                long from = last - Stopwatch.Frequency;
                long first = 0;
                int n = 0;
                foreach (long t in q)
                {
                    if (t < from) continue;
                    if (n == 0) first = t;
                    n++;
                }
                if (n < 4 || last <= first) return -1;
                return (n - 1) * (double)Stopwatch.Frequency / (last - first);
            }
        }

        public static Dictionary<int, PidFrames> Take()
        {
            lock (cntLock)
            {
                List<int> dead = null;
                long now = Stopwatch.GetTimestamp();
                foreach (KeyValuePair<int, Queue<long>> rk in recent)
                {
                    long lt = 0;
                    foreach (long t in rk.Value) lt = t;
                    if (rk.Value.Count == 0 || now - lt > Stopwatch.Frequency * 10)
                    {
                        if (dead == null) dead = new List<int>();
                        dead.Add(rk.Key);
                    }
                }
                if (dead != null) foreach (int dp in dead) recent.Remove(dp);
                Dictionary<int, PidFrames> d = counts;
                counts = new Dictionary<int, PidFrames>();
                foreach (KeyValuePair<int, PidFrames> kv in d)
                {
                    PidFrames nf = new PidFrames();
                    nf.Last = kv.Value.Last;
                    counts[kv.Key] = nf;
                }
                return d;
            }
        }
    }

    static class Setup
    {
        public static readonly List<string> Notes = new List<string>();
        const string LhmUrl = "https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/releases/download/v0.9.6/LibreHardwareMonitor.zip";
        const string LhmSha = "086d9f1b5a99e643edc2cfaaac16051685b551e4c5ac0b32a57c58c0e529c001";

        public static string DataDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PCBoost"); }
        }

        public static string SensorsDir { get { return Path.Combine(DataDir, "sensors"); } }

        public static bool FirstRun;

        public static void NgenInBackground()
        {
            try
            {
                string exe = Application.ExecutablePath;
                long stamp = File.GetLastWriteTimeUtc(exe).Ticks;
                if (Settings.NgenStamp == stamp) return;
                ThreadPool.QueueUserWorkItem(delegate {
                    try
                    {
                        Thread.Sleep(20000);
                        string ngen = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "ngen.exe");
                        if (!File.Exists(ngen)) return;
                        ProcessStartInfo psi = new ProcessStartInfo(ngen, "install \"" + exe + "\" /nologo");
                        psi.CreateNoWindow = true;
                        psi.WindowStyle = ProcessWindowStyle.Hidden;
                        psi.UseShellExecute = false;
                        using (Process pr = Process.Start(psi))
                        {
                            try { pr.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                            if (pr.WaitForExit(240000))
                            {
                                Log("ngen: код " + pr.ExitCode.ToString());
                                if (pr.ExitCode == 0) { Settings.NgenStamp = stamp; Settings.Save(); }
                            }
                            else { try { pr.Kill(); } catch { } }
                        }
                    }
                    catch (Exception ex) { Log("ngen: " + ex.Message); }
                });
            }
            catch { }
        }

        static bool Due(long at, long span)
        {
            return at == 0 || DateTime.UtcNow.Ticks - at >= span;
        }

        static void WriteManifest()
        {
            try
            {
                List<string> l = new List<string>();
                foreach (string f in Directory.GetFiles(SensorsDir))
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext == ".dll" || ext == ".sys") l.Add(Path.GetFileName(f) + "|" + new FileInfo(f).Length.ToString());
                }
                File.WriteAllLines(Path.Combine(SensorsDir, "manifest.txt"), l.ToArray());
            }
            catch { }
        }

        static bool LibOk()
        {
            try
            {
                if (!File.Exists(Path.Combine(SensorsDir, "LibreHardwareMonitorLib.dll"))) return false;
                string man = Path.Combine(SensorsDir, "manifest.txt");
                if (!File.Exists(man)) { WriteManifest(); return true; }
                foreach (string line in File.ReadAllLines(man))
                {
                    string[] p = line.Split('|');
                    if (p.Length != 2) continue;
                    FileInfo fi = new FileInfo(Path.Combine(SensorsDir, p[0]));
                    if (!fi.Exists || fi.Length.ToString() != p[1]) return false;
                }
                return true;
            }
            catch { return false; }
        }

        static void SilentWmi()
        {
            try
            {
                using (ServiceController sc = new ServiceController("Winmgmt"))
                    if (sc.Status != ServiceControllerStatus.Running)
                    {
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(8));
                    }
            }
            catch { }
        }

        public static bool NeedRun()
        {
            if (!Settings.SetupDone) { FirstRun = true; return true; }
            try { Directory.CreateDirectory(SensorsDir); } catch { }
            SilentWmi();
            if (!LibOk() && Due(Settings.SetupRepairAt, TimeSpan.TicksPerHour)) return true;
            if (!PawnInstalled() && Due(Settings.SetupPawnAt, TimeSpan.TicksPerDay)) return true;
            return false;
        }

        static void Log(string t)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                File.AppendAllText(Path.Combine(DataDir, "setup.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + t + "\r\n");
            }
            catch { }
        }

        static void CopyReplace(string src, string dst)
        {
            try { File.Copy(src, dst, true); }
            catch
            {
                try
                {
                    if (File.Exists(dst)) File.Move(dst, dst + ".old" + Environment.TickCount.ToString());
                    File.Copy(src, dst, true);
                }
                catch (Exception ex) { Log("Не удалось заменить " + Path.GetFileName(dst) + ": " + ex.Message); }
            }
        }

        static bool PawnInstalled()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO"))
                    if (k != null) return true;
            }
            catch { }
            try
            {
                if (Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO"))) return true;
            }
            catch { }
            string[] roots = { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" };
            foreach (string root in roots)
            {
                try
                {
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(root))
                    {
                        if (k == null) continue;
                        foreach (string sub in k.GetSubKeyNames())
                            using (RegistryKey sk = k.OpenSubKey(sub))
                            {
                                string dn = sk != null ? Convert.ToString(sk.GetValue("DisplayName")) : "";
                                if (dn != null && dn.IndexOf("PawnIO", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                            }
                    }
                }
                catch { }
            }
            return false;
        }

        static void InstallPawn(Action<int, string> rep)
        {
            ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c winget install --id namazso.PawnIO -e --silent --accept-source-agreements --accept-package-agreements");
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.UseShellExecute = false;
            using (Process pr = Process.Start(psi))
            {
                int tick = 0;
                while (pr != null && !pr.WaitForExit(1000))
                {
                    tick++;
                    rep(Math.Min(93, 86 + tick / 8), "Установка драйвера PawnIO");
                    if (tick > 240) { try { pr.Kill(); } catch { } break; }
                }
                Log("winget PawnIO: код " + (pr != null && pr.HasExited ? pr.ExitCode.ToString() : "?"));
            }
        }

        static void InstallSensors(Action<int, string> rep)
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
            string zip = Path.Combine(Path.GetTempPath(), "pcboost_lhm.zip");
            string tmp = Path.Combine(Path.GetTempPath(), "pcboost_lhm");
            rep(38, "Загрузка библиотеки датчиков");
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(LhmUrl);
            req.UserAgent = "PCBoost";
            req.Timeout = 30000;
            req.ReadWriteTimeout = 30000;
            using (WebResponse resp = req.GetResponse())
            using (Stream input = resp.GetResponseStream())
            using (FileStream output = File.Create(zip))
            {
                long len = resp.ContentLength, done = 0;
                byte[] buf = new byte[81920];
                int n, last = -1;
                while ((n = input.Read(buf, 0, buf.Length)) > 0)
                {
                    output.Write(buf, 0, n);
                    done += n;
                    if (len > 0)
                    {
                        int pr = 38 + (int)(done * 34 / len);
                        if (pr != last) { last = pr; rep(pr, "Загрузка библиотеки датчиков"); }
                    }
                }
            }
            string hash;
            using (SHA256 h = SHA256.Create())
            using (FileStream fs = File.OpenRead(zip))
                hash = BitConverter.ToString(h.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            if (hash != LhmSha)
            {
                try { File.Delete(zip); } catch { }
                throw new Exception("контрольная сумма не совпала");
            }
            rep(74, "Распаковка библиотеки датчиков");
            if (Directory.Exists(tmp)) Fs.DeleteTree(tmp);
            ZipFile.ExtractToDirectory(zip, tmp);
            string[] libs = Directory.GetFiles(tmp, "LibreHardwareMonitorLib.dll", SearchOption.AllDirectories);
            if (libs.Length == 0) throw new Exception("в архиве нет LibreHardwareMonitorLib.dll");
            string srcDir = Path.GetDirectoryName(libs[0]);
            foreach (string f in Directory.GetFiles(srcDir))
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext == ".dll" || ext == ".sys") CopyReplace(f, Path.Combine(SensorsDir, Path.GetFileName(f)));
            }
            rep(80, "Распаковка библиотеки датчиков");
            try { File.Delete(zip); } catch { }
            Fs.DeleteTree(tmp);
        }

        public static void RunAll(Action<int, string> rep)
        {
            Settings.SetupTries++;
            try
            {
                rep(2, "Проверка Windows и прав доступа");
                bool admin = false;
                try
                {
                    admin = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
                catch { }
                Log("Windows: " + Environment.OSVersion.VersionString + ", администратор: " + admin.ToString());
                if (!admin) Notes.Add("Первичная настройка: запуск без прав администратора, часть функций может не работать.");
                Thread.Sleep(200);

                rep(10, "Проверка .NET Framework");
                try
                {
                    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full"))
                        Log(".NET Framework release: " + (k != null ? Convert.ToString(k.GetValue("Release")) : "не найден"));
                }
                catch { }
                Thread.Sleep(200);

                rep(20, "Проверка службы WMI");
                try
                {
                    using (ServiceController sc = new ServiceController("Winmgmt"))
                        if (sc.Status != ServiceControllerStatus.Running)
                        {
                            sc.Start();
                            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(8));
                        }
                }
                catch (Exception ex) { Log("WMI: " + ex.Message); }
                Thread.Sleep(200);

                rep(28, "Подготовка папок данных");
                Directory.CreateDirectory(SensorsDir);
                try
                {
                    string probe = Path.Combine(DataDir, "write.tmp");
                    File.WriteAllText(probe, "ok");
                    File.Delete(probe);
                }
                catch (Exception ex) { Log("Папка данных недоступна для записи: " + ex.Message); }
                Thread.Sleep(200);

                rep(35, "Проверка библиотеки датчиков");
                if (!LibOk())
                {
                    Settings.SetupRepairAt = DateTime.UtcNow.Ticks;
                    try
                    {
                        InstallSensors(rep);
                        WriteManifest();
                        Notes.Add("Первичная настройка: библиотека датчиков установлена.");
                    }
                    catch (Exception ex)
                    {
                        Log("Библиотека датчиков: " + ex.Message);
                        Notes.Add("Первичная настройка: не удалось скачать библиотеку датчиков. Температура процессора будет недоступна.");
                    }
                }
                Thread.Sleep(200);

                rep(84, "Проверка драйвера PawnIO");
                if (!PawnInstalled() && (FirstRun || Due(Settings.SetupPawnAt, TimeSpan.TicksPerDay)))
                {
                    Settings.SetupPawnAt = DateTime.UtcNow.Ticks;
                    rep(86, "Установка драйвера PawnIO");
                    try { InstallPawn(rep); }
                    catch (Exception ex) { Log("PawnIO: " + ex.Message); }
                    if (PawnInstalled()) Notes.Add("Первичная настройка: драйвер PawnIO установлен.");
                    else Notes.Add("Первичная настройка: драйвер PawnIO не установлен, температура процессора может быть недоступна.");
                }
                Thread.Sleep(200);

                rep(95, "Проверка видеодрайвера NVIDIA");
                try
                {
                    bool smi = File.Exists(Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe")) ||
                        File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvidia-smi.exe"));
                    Log("nvidia-smi: " + (smi ? "найден" : "не найден"));
                }
                catch { }
                Thread.Sleep(200);

                rep(98, "Завершение настройки");
            }
            catch (Exception ex)
            {
                Log("Ошибка настройки: " + ex.Message);
                Notes.Add("Первичная настройка: ошибка — " + ex.Message);
            }
            Settings.SetupDone = true;
            Settings.Save();
            Notes.Add(FirstRun ? "Первичная настройка завершена." : "Проверка компонентов завершена.");
            rep(100, "Готово");
            Thread.Sleep(350);
        }
    }

    class SetupForm : Form
    {
        Label title, sub, step, pctLbl;
        SlimBar bar;

        public SetupForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            Text = "PC Boost";
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            ClientSize = new Size(UI.D(540), UI.D(236));
            BackColor = Theme.C(0);
            DoubleBuffered = true;

            title = new Label();
            title.AutoSize = true;
            title.Font = UI.F(18f, FontStyle.Bold);
            title.ForeColor = Theme.C(11);
            title.BackColor = Color.Transparent;
            title.Text = Loc.T(Setup.FirstRun ? "Подготовка PC Boost" : "Проверка компонентов");
            title.Left = UI.D(30); title.Top = UI.D(24);

            sub = new Label();
            sub.AutoSize = false;
            sub.Font = UI.F(9.5f, FontStyle.Regular);
            sub.ForeColor = Theme.C(9);
            sub.BackColor = Color.Transparent;
            sub.Text = Loc.T(Setup.FirstRun ? "Первый запуск: проверяю необходимые компоненты. Это займёт меньше минуты." : "Проверка компонентов: докачиваю недостающее.");
            sub.SetBounds(UI.D(32), UI.D(66), UI.D(480), UI.D(40));

            step = new Label();
            step.AutoSize = false;
            step.Font = UI.F(10.5f, FontStyle.Regular);
            step.ForeColor = Theme.C(8);
            step.BackColor = Color.Transparent;
            step.SetBounds(UI.D(32), UI.D(124), UI.D(400), UI.D(24));

            pctLbl = new Label();
            pctLbl.AutoSize = false;
            pctLbl.Font = UI.F(10.5f, FontStyle.Bold);
            pctLbl.ForeColor = Theme.C(7);
            pctLbl.BackColor = Color.Transparent;
            pctLbl.TextAlign = ContentAlignment.TopRight;
            pctLbl.SetBounds(UI.D(440), UI.D(124), UI.D(70), UI.D(24));
            pctLbl.Text = "0 %";

            bar = new SlimBar();
            bar.BackColor = Theme.C(0);
            bar.SetBounds(UI.D(32), UI.D(162), UI.D(478), UI.D(10));

            Controls.Add(title);
            Controls.Add(sub);
            Controls.Add(step);
            Controls.Add(pctLbl);
            Controls.Add(bar);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (Pen pen = new Pen(Theme.C(10)))
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        public void Report(int p, string text)
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(new MethodInvoker(delegate {
                    step.Text = Loc.T(text);
                    pctLbl.Text = p.ToString() + " %";
                    bar.Value = p;
                }));
            }
            catch { }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Thread t = new Thread(delegate() {
                try { Setup.RunAll(Report); }
                catch { }
                try { BeginInvoke(new MethodInvoker(delegate { Close(); })); } catch { }
            });
            t.IsBackground = true;
            t.Start();
        }
    }

    class SlimBar : Control
    {
        int val;
        public Color Track = Theme.C(27);
        public Color Fill1 = Theme.C(7);
        public Color Fill2 = Theme.C(29);

        public SlimBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public int Value
        {
            get { return val; }
            set { val = Math.Max(0, Math.Min(100, value)); Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            if (Width < 6 || Height < 4) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle full = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath gp = UI.Round(full, Height - 1))
            using (SolidBrush br = new SolidBrush(Track))
                e.Graphics.FillPath(br, gp);
            int w = (int)((Width - 1) * val / 100.0);
            if (w > Height)
            {
                Rectangle fr = new Rectangle(0, 0, w, Height - 1);
                using (GraphicsPath gp = UI.Round(fr, Height - 1))
                using (LinearGradientBrush br = new LinearGradientBrush(fr, Fill2, Fill1, 0f))
                    e.Graphics.FillPath(br, gp);
            }
        }
    }

    class MainForm : Form
    {
        static Color CBg1 = Theme.C(0);
        static Color CBg2 = Theme.C(1);
        static Color CSide1 = Theme.C(2);
        static Color CSide2 = Theme.C(3);
        static Color CCard1 = Theme.C(4);
        static Color CCard2 = Theme.C(5);
        static Color CBottom = Theme.C(6);
        static Color CAccent = Theme.C(7);
        static Color CText = Theme.C(8);
        static Color CMuted = Theme.C(9);
        static Color CLine = Theme.C(10);
        static Color CStrong = Theme.C(11);

        GradButton themeBtn, langBtn;
        static readonly string[] ThemeNames = { "Текущий", "Тёмный", "Светлый" };

        static void SyncColors()
        {
            CBg1 = Theme.C(0); CBg2 = Theme.C(1); CSide1 = Theme.C(2); CSide2 = Theme.C(3);
            CCard1 = Theme.C(4); CCard2 = Theme.C(5); CBottom = Theme.C(6); CAccent = Theme.C(7);
            CText = Theme.C(8); CMuted = Theme.C(9); CLine = Theme.C(10); CStrong = Theme.C(11);
        }

        static Color Mp(Dictionary<int, Color> m, Color c)
        {
            Color r;
            return m.TryGetValue(c.ToArgb(), out r) ? r : c;
        }

        void ReTheme(Control c, Dictionary<int, Color> m)
        {
            Color bc = Mp(m, c.BackColor);
            if (bc.ToArgb() != c.BackColor.ToArgb()) c.BackColor = bc;
            Color fc = Mp(m, c.ForeColor);
            if (fc.ToArgb() != c.ForeColor.ToArgb()) c.ForeColor = fc;
            GradientPanel gp = c as GradientPanel;
            if (gp != null) { gp.C1 = Mp(m, gp.C1); gp.C2 = Mp(m, gp.C2); gp.Reset(); }
            GradButton gb = c as GradButton;
            if (gb != null) { gb.C1 = Mp(m, gb.C1); gb.C2 = Mp(m, gb.C2); gb.Outline = Mp(m, gb.Outline); gb.Invalidate(); }
            SlimBar sb = c as SlimBar;
            if (sb != null) { sb.Track = Mp(m, sb.Track); sb.Fill1 = Mp(m, sb.Fill1); sb.Fill2 = Mp(m, sb.Fill2); sb.Invalidate(); }
            LinkLabel ll = c as LinkLabel;
            if (ll != null) { ll.LinkColor = Mp(m, ll.LinkColor); ll.ActiveLinkColor = Mp(m, ll.ActiveLinkColor); ll.VisitedLinkColor = Mp(m, ll.VisitedLinkColor); }
            LineGraph lg = c as LineGraph;
            if (lg != null) { lg.Line = Mp(m, lg.Line); lg.Grid = Mp(m, lg.Grid); lg.Invalidate(); }
            ListView lvw = c as ListView;
            if (lvw != null)
                foreach (ListViewItem it in lvw.Items)
                {
                    it.ForeColor = Mp(m, it.ForeColor);
                    it.BackColor = Mp(m, it.BackColor);
                    foreach (ListViewItem.ListViewSubItem si in it.SubItems)
                    {
                        si.ForeColor = Mp(m, si.ForeColor);
                        si.BackColor = Mp(m, si.BackColor);
                    }
                }
            foreach (Control ch in c.Controls) ReTheme(ch, m);
        }

        [DllImport("user32.dll")]
        static extern bool RedrawWindow(IntPtr h, IntPtr r, IntPtr rgn, uint flags);

        void ApplyTheme(int idx)
        {
            Color[] o = Theme.Pal(Theme.Cur);
            Color[] n = Theme.Pal(idx);
            Dictionary<int, Color> map = new Dictionary<int, Color>();
            for (int i = 0; i < o.Length; i++)
            {
                int key = o[i].ToArgb();
                if (!map.ContainsKey(key)) map[key] = n[i];
            }
            Theme.Cur = idx;
            Settings.ThemeIdx = idx;
            SaveLater();
            SyncColors();
            bool redraw = IsHandleCreated && Visible;
            GradButton.Instant = true;
            ScrollHost.Quiet = true;
            if (redraw) SendMessage(Handle, 0x000B, IntPtr.Zero, IntPtr.Zero);
            SuspendLayout();
            try { ReTheme(this, map); }
            finally
            {
                ResumeLayout(false);
                GradButton.Instant = false;
                ScrollHost.Quiet = false;
                if (redraw) SendMessage(Handle, 0x000B, (IntPtr)1, IntPtr.Zero);
            }
            foreach (ScrollHost h in ScrollHost.All) h.Dirty();
            if (lv != null && lv.IsHandleCreated) UI.Dark(lv);
            if (logBox != null && logBox.IsHandleCreated) UI.Dark(logBox);
            UpdateThemeButton();
            BuildTrayMenu();
            if (redraw) RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0004 | 0x0080 | 0x0100);
        }

        void UpdateThemeButton()
        {
            if (themeBtn != null) themeBtn.Text = "Стиль: " + ThemeNames[Theme.Cur];
        }

        void RefreshListLang()
        {
            if (lv == null) return;
            foreach (ListViewItem it in lv.Items)
            {
                string[] info;
                string key = it.Tag as string;
                if (key != null && Info.TryGetValue(key, out info))
                {
                    it.Text = Loc.T(info[0]);
                    if (it.SubItems.Count > 1) it.SubItems[1].Text = Loc.T(info[1]);
                }
            }
            if (lv.Columns.Count > 1)
            {
                lv.Columns[0].Text = Loc.T("Название");
                lv.Columns[1].Text = Loc.T("Описание");
            }
        }

        void ToggleLang()
        {
            Loc.Set(!Loc.En);
            Settings.Lang = Loc.En ? "EN" : "RU";
            Settings.Save();
            if (langBtn != null) langBtn.Text = Loc.En ? "RU" : "ENG";
            RefreshListLang();
            UpdateThemeButton();
            LayoutBottom();
            LayoutOpt(); LayoutExp(); LayoutSt(); LayoutWel(); LayoutCfg(); LayoutMon(); LayoutOv();
            Invalidate(true);
        }

        GradientPanel sidebar, content, bottom;
        Panel pageClean, pageNet;
        GradientPanel cardZap, cardTg;
        NavItem navClean, navNet;
        List<NavItem> navs = new List<NavItem>();
        List<GradButton> allBtns = new List<GradButton>();
        Label status;
        LinkLabel logToggle;
        ListView lv;
        SlimBar bar;
        TextBox logBox;
        List<CleanTask> tasks;
        GradButton btnAll, btnNone, btnRun;
        Panel footer;
        Panel pageCfg;
        ScrollHost cfgHost;
        NavItem navCfg;
        GradButton btnCfgRefresh;
        Label cfgState;
        List<GradientPanel> cfgCards = new List<GradientPanel>();
        PcDiagram cfgDiag;
        System.Windows.Forms.Timer cfgLiveTimer;

        bool cfgBusy;

        void CfgLiveTick()
        {
            if (cfgDiag == null || cfgBusy) return;
            cfgBusy = true;
            ThreadPool.QueueUserWorkItem(delegate {
                SysMon.MonSlow r = null;
                try { r = SysMon.Slow(true, false, true); } catch { }
                try
                {
                    BeginInvoke((Action)delegate {
                        cfgBusy = false;
                        if (r == null || cfgDiag == null) return;
                        cfgDiag.CpuTemp = r.CpuTemp > -200 ? (int)Math.Round(r.CpuTemp) : -1000;
                        cfgDiag.GpuTemp = r.GpuTemp > -200 ? (int)Math.Round(r.GpuTemp) : -1000;
                        cfgDiag.CpuMhz = r.CpuMhz > 0 ? (int)Math.Round(r.CpuMhz) : -1;
                        cfgDiag.GpuLoad = r.GpuLoad;
                        cfgDiag.VramUsed = r.VramUsedMb;
                        cfgDiag.VramTotal = r.VramTotalMb;
                        cfgDiag.Invalidate();
                    });
                }
                catch { cfgBusy = false; }
            });
        }
        bool cfgLoaded = false;
        bool cfgLoading = false;
        Panel pageOpt, optFooter;
        ScrollHost optHost;
        NavItem navOpt;
        List<Tweak> optTweaks;
        List<GradientPanel> optCards = new List<GradientPanel>();
        GradButton btnOptAll, btnOptDef;
        bool optLoading = false;
        Panel pageSt;
        ScrollHost stHost;
        NavItem navSt;
        List<StartupItem> stItems = new List<StartupItem>();
        List<GradientPanel> stCards = new List<GradientPanel>();
        Label stState;
        ToolTip stTip = new ToolTip();
        GradButton btnStRefresh;
        bool stLoading, stLoaded, stSuppress;
        Panel pageWel, pageExp, expFooter;
        ScrollHost welHost, expHost;
        NavItem navWel;
        List<GradientPanel> welCards = new List<GradientPanel>();
        NavItem navExp;
        List<Tweak> tweaks;
        List<GradientPanel> expCards = new List<GradientPanel>();
        GradButton btnExpAll, btnExpDef, btnExpRestart;
        bool expLoading = false;
        bool logOpen = false;
        bool busy = false;
        string lastLabel = "";

        static readonly Dictionary<string, string[]> Info = new Dictionary<string, string[]>
        {
            { "temp",     new string[] { "Временные файлы пользователя", "Остатки работы программ в папке %temp%" } },
            { "wintemp",  new string[] { "Временные файлы Windows", "Системная папка Windows\\Temp" } },
            { "cleanmgr", new string[] { "Очистка диска", "Встроенная утилита Windows: эскизы, отчёты, файлы установки" } },
            { "wu",       new string[] { "Кэш обновлений Windows", "Скачанные файлы обновлений. На время очистки службы остановятся" } },
            { "prefetch", new string[] { "Prefetch", "Кэш быстрого запуска программ" } },
            { "browsers", new string[] { "Кэш браузеров", "Chrome, Edge, Brave и Firefox. Пароли и сессии останутся" } },
            { "recycle",  new string[] { "Корзина", "Удаляется безвозвратно и в «Выбрать всё» не входит" } },
            { "dns",      new string[] { "Кэш DNS", "Сбрасывает сохранённые адреса сайтов" } },
            { "store",    new string[] { "Кэш Microsoft Store", "Поможет, если магазин работает со сбоями" } },
            { "shaders",  new string[] { "Кэш шейдеров", "NVIDIA, AMD и DirectX. Игры пересоберут его сами" } },
            { "dumps",    new string[] { "Отчёты об ошибках и дампы", "После удаления причины сбоев разобрать не получится" } },
            { "thumbs",   new string[] { "Кэш эскизов и значков", "Миниатюры файлов в Проводнике" } }
        };

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style |= 0x00020000 | 0x00080000;
                return cp;
            }
        }

        bool resizing;
        DateTime resizeAt;
        Queue<Control> warmQ;
        System.Windows.Forms.Timer warmTimer;

        void StartPrewarm()
        {
            try { LayoutOpt(); LayoutExp(); LayoutSt(); LayoutWel(); LayoutCfg(); LayoutOv(); } catch { }
            warmQ = new Queue<Control>();
            foreach (ScrollHost h in ScrollHost.All)
                foreach (Control c in h.Controls)
                    if (!(c is SlimScroll)) warmQ.Enqueue(c);
            warmTimer = new System.Windows.Forms.Timer();
            warmTimer.Interval = 30;
            warmTimer.Tick += delegate {
                if (resizing || MouseButtons != MouseButtons.None) return;
                for (int i = 0; i < 3 && warmQ.Count > 0; i++)
                {
                    Control c = warmQ.Dequeue();
                    if (!c.IsDisposed) ScrollHost.Warm(c);
                }
                if (warmQ.Count == 0) { warmTimer.Stop(); warmTimer.Dispose(); warmTimer = null; }
            };
            warmTimer.Start();
        }

        void HealResize()
        {
            if (!resizing) return;
            resizing = false;
            GradientPanel.Freeze = false;
            ResumeLayout(true);
            Invalidate(true);
        }

        static void Buffered(Control c)
        {
            try
            {
                typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(c, true, null);
            }
            catch { }
        }

        public MainForm()
        {
            Text = "PC Boost";
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            FormBorderStyle = FormBorderStyle.None;
            Padding = new Padding(UI.D(6));
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(UI.D(1080), UI.D(700));
            MinimumSize = new Size(UI.D(980), UI.D(640));
            StartPosition = FormStartPosition.CenterScreen;
            Font = UI.F(10f, FontStyle.Regular);
            BackColor = CBg1;
            ForeColor = CText;
            DoubleBuffered = true;
            tasks = Cleaner.All();

            Resize += delegate { if (WindowState == FormWindowState.Maximized) WindowState = FormWindowState.Normal; SyncTimers(); };
            VisibleChanged += delegate { SyncTimers(); };
            ResizeBegin += delegate { resizing = true; resizeAt = DateTime.UtcNow; GradientPanel.Freeze = true; SuspendLayout(); };
            ResizeEnd += delegate { HealResize(); };
            Activated += delegate { HealResize(); Invalidate(true); };
            Resize += delegate { if (resizing) resizeAt = DateTime.UtcNow; };
            System.Windows.Forms.Timer healTimer = new System.Windows.Forms.Timer();
            healTimer.Interval = 1500;
            healTimer.Tick += delegate {
                if (resizing && MouseButtons == MouseButtons.None && (DateTime.UtcNow - resizeAt).TotalSeconds > 2) HealResize();
            };
            healTimer.Start();

            content = new GradientPanel();
            content.C1 = CBg1; content.C2 = CBg2; content.Angle = 45f;
            content.Dock = DockStyle.Fill;
            Controls.Add(content);

            BuildBottom();
            BuildSidebar();
            BuildWelPage();
            BuildCleanPage();
            BuildNetPage();
            BuildCfgPage();
            BuildExpPage();
            BuildStPage();
            BuildOptPage();
            BuildMonPage();
            BuildOvPage();
            BuildScrPage();
            BuildWinButtons();
            AttachDrag(this);
            BuildToast();
            BuildTray();
            Application.AddMessageFilter(new WheelFilter());

            Controls.SetChildIndex(content, 0);
            int lp0 = Settings.LastPage;
            SetPage(lp0 >= 0 && lp0 < navs.Count ? lp0 : 0);
            Shown += delegate { BeginInvoke(new MethodInvoker(delegate { System.Windows.Forms.Timer t0 = new System.Windows.Forms.Timer(); t0.Interval = 700; t0.Tick += delegate { t0.Stop(); t0.Dispose(); StartPrewarm(); }; t0.Start(); })); };
            Shown += delegate {
                try
                {
                    foreach (string n in Setup.Notes) AppendLog(n);
                    Setup.Notes.Clear();
                    Setup.NgenInBackground();
                }
                catch { }
            };
            Shown += delegate { LayoutFooter(); FitColumns(); if (hotkeyFail) AppendLog(Loc.T("Не удалось назначить сочетание: ") + HotName(Settings.OvHotMod, Settings.OvHotKey));
                if (scrHotFail) AppendLog(Loc.T("Не удалось назначить сочетание: ") + HotName(Settings.ScrHotMod, Settings.ScrHotKey));
                if (quickHotFail) AppendLog(Loc.T("Не удалось назначить сочетание: ") + HotName(Settings.QuickHotMod, Settings.QuickHotKey)); };
            FormClosed += delegate { try { FpsMon.Desired = false; FpsMon.Sync(); SysMon.Shutdown(); Settings.Save(); } catch { } if (overlay != null) { overlay.Dispose(); overlay = null; } };
            AppendLog("Программа запущена.");
        }

        [DllImport("user32.dll")]
        static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == HotId) { ToggleOverlay(); return; }
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == ScrHotId) { BeginInvoke(new MethodInvoker(delegate { StartCapture(); })); return; }
            if (m.Msg == 0x0312 && m.WParam.ToInt32() == QuickHotId) { BeginInvoke(new MethodInvoker(delegate { QuickCapture(); })); return; }
            if (m.Msg == 0x0112 && (m.WParam.ToInt64() & 0xFFF0) == 0xF030) return;
            if (m.Msg == 0x84 && WindowState == FormWindowState.Normal)
            {
                int lp = unchecked((int)(long)m.LParam);
                Point pt = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                int g = UI.D(8);
                bool l = pt.X <= g, r = pt.X >= ClientSize.Width - g, t = pt.Y <= g, b = pt.Y >= ClientSize.Height - g;
                int hit = 0;
                if (t && l) hit = 13; else if (t && r) hit = 14; else if (b && l) hit = 16; else if (b && r) hit = 17;
                else if (l) hit = 10; else if (r) hit = 11; else if (t) hit = 12; else if (b) hit = 15;
                if (hit != 0) { m.Result = (IntPtr)hit; return; }
            }
            base.WndProc(ref m);
        }

        void BuildWinButtons()
        {
            WinBtn bMin = new WinBtn(0);
            WinBtn bClose = new WinBtn(2);
            bMin.Click += delegate { WindowState = FormWindowState.Minimized; };
            bClose.Click += delegate { Close(); };
            content.Controls.Add(bMin);
            content.Controls.Add(bClose);
            Action place = delegate {
                int x = content.ClientSize.Width - bClose.Width;
                bClose.Left = x; bMin.Left = x - bMin.Width;
                bMin.Top = 0; bClose.Top = 0;
            };
            content.Resize += delegate { place(); };
            place();
            bMin.BringToFront(); bClose.BringToFront();
        }

        void AttachDrag(Control root)
        {
            foreach (Control c in root.Controls)
            {
                bool ok = (c is Panel) || (c is Label && !(c is LinkLabel) && !(c is NavItem) && !(c is WinBtn) && !(c.Tag is string));
                if (ok)
                {
                    c.MouseDown += delegate(object o, MouseEventArgs e) {
                        if (e.Button == MouseButtons.Left && WindowState == FormWindowState.Normal)
                        {
                            ReleaseCapture();
                            SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
                        }
                    };
                }
                AttachDrag(c);
            }
        }

        GradButton MakeBtn(string text, int kind)
        {
            GradButton b = new GradButton();
            b.Pill = true;
            b.NoFocus();
            b.Text = text;
            b.Height = UI.D(42);
            b.Font = UI.F(10f, FontStyle.Bold);
            b.ForeColor = CStrong;
            if (kind == 1)
            {
                b.C1 = Theme.C(12); b.C2 = Theme.C(13);
                b.ForeColor = Theme.C(14);
            }
            else
            {
                b.C1 = Theme.C(15); b.C2 = Theme.C(16);
                b.Outline = Theme.C(17);
                b.ForeColor = CText;
            }
            allBtns.Add(b);
            return b;
        }

        Label MakeLabel(string text, float size, FontStyle style, Color color)
        {
            Label l = new LocLabel();
            l.Text = text;
            l.AutoSize = true;
            l.Font = UI.F(size, style);
            l.ForeColor = color;
            l.BackColor = Color.Transparent;
            return l;
        }

        void BuildSidebar()
        {
            sidebar = new GradientPanel();
            sidebar.C1 = CSide1; sidebar.C2 = CSide2; sidebar.Angle = 90f;
            sidebar.Dock = DockStyle.Left;
            sidebar.Width = UI.D(258);
            Controls.Add(sidebar);

            Label logo = MakeLabel("PC Boost", 16f, FontStyle.Bold, CStrong);
            logo.Left = UI.D(24); logo.Top = UI.D(26);
            sidebar.Controls.Add(logo);
            Label tag = MakeLabel("Порядок на вашем ПК", 9.5f, FontStyle.Regular, CMuted);
            tag.Left = UI.D(26); tag.Top = UI.D(60);
            sidebar.Controls.Add(tag);

            navWel = MakeNav("Приветствие", UI.D(112));
            navWel.Click += delegate { if (!busy && !navDragged) SetPage(0); };
            sidebar.Controls.Add(navWel);
            navClean = MakeNav("Очистка Windows", UI.D(156));
            navNet = MakeNav("YouTube, Discord, Telegram", UI.D(200));
            navClean.Click += delegate { if (!busy && !navDragged) SetPage(1); };
            navNet.Click += delegate { if (!busy && !navDragged) SetPage(2); };
            sidebar.Controls.Add(navClean);
            sidebar.Controls.Add(navNet);
            navCfg = MakeNav("PC Config", UI.D(244));
            navCfg.Click += delegate { if (!busy && !navDragged) SetPage(3); };
            sidebar.Controls.Add(navCfg);
            navExp = MakeNav("Настройка проводника", UI.D(288));
            navExp.Click += delegate { if (!busy && !navDragged) SetPage(4); };
            sidebar.Controls.Add(navExp);
            navSt = MakeNav("Автозагрузка", UI.D(332));
            navSt.Click += delegate { if (!busy && !navDragged) SetPage(5); };
            sidebar.Controls.Add(navSt);
            navOpt = MakeNav("Оптимизация", UI.D(376));
            navOpt.Click += delegate { if (!busy && !navDragged) SetPage(6); };
            sidebar.Controls.Add(navOpt);
            navMon = MakeNav("Мониторинг", UI.D(420));
            navMon.Click += delegate { if (!busy && !navDragged) SetPage(7); };
            sidebar.Controls.Add(navMon);
            navOv = MakeNav("Оверлей", UI.D(464));
            navOv.Click += delegate { if (!busy && !navDragged) SetPage(8); };
            sidebar.Controls.Add(navOv);
            navScr = MakeNav("Скриншот", UI.D(508));
            navScr.Click += delegate { if (!busy && !navDragged) SetPage(9); };
            sidebar.Controls.Add(navScr);
            navPf = MakeNav("Файл подкачки", UI.D(552));
            navPf.Click += delegate { if (!busy && !navDragged) SetPage(10); };
            sidebar.Controls.Add(navPf);

            for (int k = 0; k < navs.Count; k++) { navs[k].Tag = k; AttachNavMenu(navs[k]); navs[k].MouseDown += NavDown; navs[k].MouseMove += NavMove; navs[k].MouseUp += NavUp; }
            LoadNavOrder();
            ApplyNavOrder();
            logo.Click += LogoClick;
            tag.Click += LogoClick;

            Label adm = MakeLabel("Запущено от администратора", 9f, FontStyle.Regular, CMuted);
            adm.Left = UI.D(24); adm.Top = UI.D(560);
            sidebar.Controls.Add(adm);
            sidebar.Resize += delegate { adm.Top = sidebar.Height - UI.D(42); };
            Label about = MakeLabel("О программе", 9f, FontStyle.Underline, CMuted);
            about.Left = UI.D(24); about.Cursor = Cursors.Hand; about.Tag = "nodrag";
            about.MouseEnter += delegate { about.ForeColor = Theme.C(7); };
            about.MouseLeave += delegate { about.ForeColor = Theme.C(9); };
            about.Click += delegate { AboutDialog.Show(this); };
            sidebar.Controls.Add(about);
            sidebar.Resize += delegate { about.Top = sidebar.Height - UI.D(22); };

            themeBtn = MakeBtn("Стиль: Текущий", 0);
            themeBtn.Width = UI.D(150); themeBtn.Height = UI.D(34);
            themeBtn.Font = UI.F(9.5f, FontStyle.Bold);
            themeBtn.Left = UI.D(16);
            themeBtn.Click += delegate { ApplyTheme((Theme.Cur + 1) % 3); };
            langBtn = MakeBtn(Loc.En ? "RU" : "ENG", 0);
            langBtn.Width = UI.D(64); langBtn.Height = UI.D(34);
            langBtn.Font = UI.F(9.5f, FontStyle.Bold);
            langBtn.Left = UI.D(174);
            langBtn.Click += delegate { ToggleLang(); };
            sidebar.Controls.Add(themeBtn);
            sidebar.Controls.Add(langBtn);
            UpdateThemeButton();
            sidebar.Resize += delegate { themeBtn.Top = sidebar.Height - UI.D(92); langBtn.Top = themeBtn.Top; };
            logo.Tag = "nodrag"; tag.Tag = "nodrag";
        }

        List<int> navOrder = new List<int>();
        int logoClicks;
        DateTime logoLast = DateTime.MinValue;

        string NavFile
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PCBoost\\nav.txt"); }
        }

        void LoadNavOrder()
        {
            navOrder.Clear();
            try
            {
                if (File.Exists(NavFile))
                    foreach (string part in File.ReadAllText(NavFile).Split(','))
                    {
                        int v;
                        if (int.TryParse(part.Trim(), out v) && v >= 0 && v < navs.Count && !navOrder.Contains(v)) navOrder.Add(v);
                    }
            }
            catch { }
            for (int k = 0; k < navs.Count; k++) if (!navOrder.Contains(k)) navOrder.Add(k);
            navOrder.Remove(0);
            navOrder.Insert(0, 0);
        }

        void SaveNavOrder()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(NavFile));
                string[] a = new string[navOrder.Count];
                for (int i = 0; i < a.Length; i++) a[i] = navOrder[i].ToString();
                File.WriteAllText(NavFile, string.Join(",", a));
            }
            catch { }
        }

        void ApplyNavOrder()
        {
            for (int i = 0; i < navOrder.Count; i++) navs[navOrder[i]].Top = UI.D(112 + 40 * i);
        }

        void MoveNav(int page, int d)
        {
            int idx = navOrder.IndexOf(page);
            int j = idx + d;
            if (page == 0 || idx < 0 || j < 1 || j >= navOrder.Count) return;
            int tmp = navOrder[idx]; navOrder[idx] = navOrder[j]; navOrder[j] = tmp;
            ApplyNavOrder();
            SaveNavOrder();
        }

        void AttachNavMenu(NavItem n)
        {
            int page = (int)n.Tag;
            if (page == 0) return;
            ContextMenuStrip m = new ContextMenuStrip();
            m.Items.Add("Переместить выше", null, delegate { MoveNav(page, -1); });
            m.Items.Add("Переместить ниже", null, delegate { MoveNav(page, 1); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Сбросить порядок", null, delegate {
                navOrder.Clear();
                for (int k = 0; k < navs.Count; k++) navOrder.Add(k);
                ApplyNavOrder();
                SaveNavOrder();
            });
            n.ContextMenuStrip = m;
        }

        NavItem dragNav;
        int dragStartY, dragOffset;
        bool navDragged;

        void NavDown(object o, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if ((int)((NavItem)o).Tag == 0) { dragNav = null; navDragged = false; return; }
            dragNav = (NavItem)o;
            dragStartY = Cursor.Position.Y;
            dragOffset = dragNav.Top;
            navDragged = false;
        }

        List<int> OrderWithDrag(int target)
        {
            int page = (int)dragNav.Tag;
            List<int> l = new List<int>(navOrder);
            l.Remove(page);
            l.Insert(Math.Max(1, Math.Min(target, l.Count)), page);
            return l;
        }

        int DragTarget()
        {
            int step = UI.D(40);
            return (dragNav.Top - UI.D(112) + step / 2) / step;
        }

        void NavMove(object o, MouseEventArgs e)
        {
            if (dragNav == null || e.Button != MouseButtons.Left) return;
            int dy = Cursor.Position.Y - dragStartY;
            if (!navDragged && Math.Abs(dy) < UI.D(6)) return;
            navDragged = true;
            dragNav.BringToFront();
            int minTop = UI.D(112 + 40);
            int maxTop = UI.D(112) + UI.D(40) * (navs.Count - 1);
            dragNav.Top = Math.Max(minTop, Math.Min(maxTop, dragOffset + dy));
            List<int> l = OrderWithDrag(DragTarget());
            for (int i = 0; i < l.Count; i++)
                if (navs[l[i]] != dragNav) navs[l[i]].Top = UI.D(112 + 40 * i);
        }

        void NavUp(object o, MouseEventArgs e)
        {
            if (dragNav == null) return;
            if (navDragged)
            {
                navOrder = OrderWithDrag(DragTarget());
                ApplyNavOrder();
                SaveNavOrder();
            }
            dragNav = null;
        }

        void LogoClick(object o, EventArgs e)
        {
            if ((DateTime.Now - logoLast).TotalSeconds > 3) logoClicks = 0;
            logoLast = DateTime.Now;
            logoClicks++;
            if (logoClicks >= 5) { logoClicks = 0; ShowCat(); }
        }

        void ShowCat()
        {
            ThreadPool.QueueUserWorkItem(delegate {
                byte[] data = null;
                try
                {
                    string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cats");
                    if (Directory.Exists(dir))
                    {
                        string[] f = Directory.GetFiles(dir, "*.gif");
                        if (f.Length > 0) data = File.ReadAllBytes(f[new Random().Next(f.Length)]);
                    }
                    if (data == null)
                    {
                        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
                        using (WebClient wc = new WebClient()) data = wc.DownloadData("https://cataas.com/cat/gif");
                    }
                }
                catch { }
                if (data == null || data.Length > 10000000) return;
                try { BeginInvoke(new MethodInvoker(delegate { CatForm.ShowCat(this, data); })); } catch { }
            });
        }

        NavItem MakeNav(string text, int y)
        {
            NavItem n = new NavItem();
            n.Text = text;
            n.Font = UI.F(10.5f, FontStyle.Regular);
            n.ForeColor = CText;
            n.Left = UI.D(12); n.Top = y; n.Width = UI.D(234); n.Height = UI.D(36);
            navs.Add(n);
            return n;
        }

        void BuildBottom()
        {
            bottom = new GradientPanel();
            bottom.C1 = CBottom; bottom.C2 = CBottom; bottom.Angle = 90f;
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = UI.D(86);
            Controls.Add(bottom);

            status = MakeLabel("Готово к работе", 10.5f, FontStyle.Regular, CText);
            status.Left = UI.D(32); status.Top = UI.D(14);
            bottom.Controls.Add(status);

            logToggle = new LocLinkLabel();
            logToggle.Text = "Показать журнал";
            logToggle.AutoSize = true;
            logToggle.LinkColor = CAccent;
            logToggle.ActiveLinkColor = CStrong;
            logToggle.LinkBehavior = LinkBehavior.HoverUnderline;
            logToggle.BackColor = Color.Transparent;
            logToggle.Font = UI.F(10f, FontStyle.Regular);
            logToggle.Top = UI.D(15);
            logToggle.Click += delegate { ToggleLog(); };
            bottom.Controls.Add(logToggle);

            bar = new SlimBar();
            bar.BackColor = CBottom;
            bar.Left = UI.D(32); bar.Top = UI.D(48); bar.Height = UI.D(8);
            bottom.Controls.Add(bar);

            logBox = new TextBox();
            logBox.Left = UI.D(32); logBox.Top = UI.D(76); logBox.Height = UI.D(120);
            logBox.Multiline = true; logBox.ReadOnly = true;
            logBox.BorderStyle = BorderStyle.None;
            logBox.BackColor = Theme.C(18);
            logBox.ForeColor = CText;
            logBox.Font = new Font("Consolas", 9.5f);
            logBox.ScrollBars = ScrollBars.Vertical;
            logBox.Visible = false;
            bottom.Controls.Add(logBox);

            bottom.Resize += delegate { LayoutBottom(); };
            LayoutBottom();
        }

        void LayoutBottom()
        {
            int w = Math.Max(300, bottom.Width - UI.D(64));
            bar.Width = w;
            logBox.Width = w;
            logToggle.Left = bottom.Width - UI.D(32) - logToggle.Width;
        }

        void ToggleLog()
        {
            logOpen = !logOpen;
            logBox.Visible = logOpen;
            bottom.Height = logOpen ? UI.D(86 + 140) : UI.D(86);
            logToggle.Text = logOpen ? "Скрыть журнал" : "Показать журнал";
            LayoutBottom();
            if (logOpen)
            {
                UI.Dark(logBox);
                logBox.SelectionStart = logBox.TextLength;
                logBox.ScrollToCaret();
            }
        }

        void AppendLog(string line)
        {
            logBox.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + Loc.T(line) + "\r\n");
        }

        void BuildCleanPage()
        {
            pageClean = new Panel();
            pageClean.Dock = DockStyle.Fill;
            pageClean.BackColor = Color.Transparent;
            content.Controls.Add(pageClean);

            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = UI.D(92);
            header.BackColor = Color.Transparent;
            Label t = MakeLabel("Очистка Windows", 20f, FontStyle.Bold, CStrong);
            t.Left = UI.D(32); t.Top = UI.D(14);
            Label sub = MakeLabel("Выберите, что удалить. Файлы, занятые программами, пропускаются автоматически.", 10.5f, FontStyle.Regular, CMuted);
            sub.Left = UI.D(34); sub.Top = UI.D(54);
            header.Controls.Add(t);
            header.Controls.Add(sub);
            pageClean.Controls.Add(header);

            footer = new Panel();
            footer.Dock = DockStyle.Bottom;
            footer.Height = UI.D(68);
            footer.BackColor = Color.Transparent;
            pageClean.Controls.Add(footer);

            Panel host = new Panel();
            host.Dock = DockStyle.Fill;
            host.BackColor = Color.Transparent;
            host.Padding = new Padding(UI.D(32), 0, UI.D(32), 0);
            pageClean.Controls.Add(host);

            lv = new ListView();
            lv.Dock = DockStyle.Fill;
            Buffered(lv);
            lv.View = View.Details;
            lv.CheckBoxes = true;
            lv.FullRowSelect = true;
            lv.HeaderStyle = ColumnHeaderStyle.None;
            lv.BorderStyle = BorderStyle.None;
            lv.BackColor = Theme.C(19);
            lv.ForeColor = CText;
            lv.Font = UI.F(10.5f, FontStyle.Regular);
            lv.Columns.Add("Название", UI.D(290));
            lv.Columns.Add("Описание", UI.D(500));
            ImageList il = new ImageList();
            il.ImageSize = new Size(1, UI.D(36));
            lv.SmallImageList = il;
            foreach (CleanTask ct in tasks)
            {
                string[] info = Info[ct.Key];
                ListViewItem it = new ListViewItem(Loc.T(info[0]));
                it.SubItems.Add(Loc.T(info[1]));
                it.SubItems[1].ForeColor = CMuted;
                it.UseItemStyleForSubItems = false;
                it.Tag = ct.Key;
                lv.Items.Add(it);
            }
            lv.ItemCheck += delegate(object o, ItemCheckEventArgs e) { if (busy) e.NewValue = e.CurrentValue; };
            lv.HandleCreated += delegate { UI.Dark(lv); };
            lv.Resize += delegate { FitColumns(); };
            host.Controls.Add(lv);

            btnAll = MakeBtn("Выбрать всё, кроме корзины", 0);
            btnAll.Width = UI.D(250);
            btnAll.Click += delegate {
                foreach (ListViewItem it in lv.Items) it.Checked = (string)it.Tag != "recycle";
            };
            btnNone = MakeBtn("Снять выбор", 0);
            btnNone.Width = UI.D(140);
            btnNone.Click += delegate { foreach (ListViewItem it in lv.Items) it.Checked = false; };
            btnRun = MakeBtn("Очистить", 1);
            btnRun.Width = UI.D(180);
            btnRun.Height = UI.D(44);
            btnRun.Font = UI.F(11f, FontStyle.Bold);
            btnRun.Click += delegate {
                List<string> keys = new List<string>();
                foreach (ListViewItem it in lv.Items) if (it.Checked) keys.Add((string)it.Tag);
                if (keys.Count == 0) { LocMsg.Show("Отметьте хотя бы один пункт.", Text); return; }
                if (keys.Contains("recycle") && LocMsg.Show("Корзина будет очищена безвозвратно. Продолжить?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                RunJob("Очистка: " + string.Join(", ", keys.ToArray()), delegate(ProgressCb cb) { return Cleaner.RunSelected(keys, cb); },
                    delegate(string r) {
                        if (r == null || !r.StartsWith("Выполнено пунктов")) return;
                        foreach (ListViewItem it in lv.Items) it.Checked = false;
                        string body = "Удалено файлов: " + Fs.Files.ToString("N0") + "\n"
                            + "Размер: " + Fs.Fmt(Fs.Bytes) + "\n"
                            + "Освобождено на диске: " + (Cleaner.LastFreed > 0 ? Fs.Fmt(Cleaner.LastFreed) : "0 (заметных изменений нет)");
                        if (keys.Contains("cleanmgr")) body += "\nФайлы встроенной «Очистки диска» в подсчёт не входят.";
                        ShowToast("Очистка завершена", body);
                    });
            };
            footer.Controls.Add(btnAll);
            footer.Controls.Add(btnNone);
            footer.Controls.Add(btnRun);

            footer.Resize += delegate { LayoutFooter(); };
            footer.SizeChanged += delegate { LayoutFooter(); };
            pageClean.VisibleChanged += delegate { LayoutFooter(); };
            LayoutFooter();

            host.BringToFront();
            FitColumns();
        }

        void LayoutFooter()
        {
            if (footer == null || btnAll == null) return;
            int top = (footer.Height - btnAll.Height) / 2;
            btnAll.Left = UI.D(32); btnAll.Top = top;
            btnNone.Left = btnAll.Left + btnAll.Width + UI.D(12); btnNone.Top = top;
            btnRun.Left = footer.ClientSize.Width - UI.D(32) - btnRun.Width;
            btnRun.Top = (footer.Height - btnRun.Height) / 2;
        }

        void FitColumns()
        {
            if (lv == null || lv.Columns.Count < 2) return;
            int first = UI.D(290);
            lv.Columns[0].Width = first;
            lv.Columns[1].Width = Math.Max(UI.D(200), lv.ClientSize.Width - first - UI.D(4));
        }

        void LayoutClean()
        {
            FitColumns();
            LayoutFooter();
        }

        Panel pageMon;
        ScrollHost monHost;
        NavItem navMon;
        System.Windows.Forms.Timer monTimer;
        GradientPanel monCpuCard, monMemCard, monGpuCard;
        LineGraph gCpu, gMem, gGpu;
        Label monCpuVal, monCpuInfo, monCpuFreq, monCpuTemp;
        Label monMemVal, monMemInfo, monMemFreq;
        Label monGpuVal, monGpuName, monGpuInfo, monGpuLoad, monGpuTemp;
        GradButton[] monChips;
        Label monFilterLbl;
        static readonly string[] MonChipNames = { "Процессор", "ОЗУ", "Видеокарта" };
        int monTick;
        bool monSlowBusy;
        double monVramPct = -1;

        void BuildMonPage()
        {
            pageMon = new Panel();
            pageMon.Dock = DockStyle.Fill;
            pageMon.BackColor = Color.Transparent;
            content.Controls.Add(pageMon);

            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = UI.D(132);
            header.BackColor = Color.Transparent;
            Label t = MakeLabel("Мониторинг", 20f, FontStyle.Bold, CStrong);
            t.Left = UI.D(32); t.Top = UI.D(14);
            Label sub = MakeLabel("Загрузка, частота и температура процессора, память и видеокарта в реальном времени.", 10.5f, FontStyle.Regular, CMuted);
            sub.Left = UI.D(34); sub.Top = UI.D(54);
            header.Controls.Add(t);
            header.Controls.Add(sub);

            monFilterLbl = MakeLabel("Фильтр:", 10f, FontStyle.Bold, CMuted);
            monFilterLbl.Left = UI.D(34); monFilterLbl.Top = UI.D(94);
            header.Controls.Add(monFilterLbl);
            monChips = new GradButton[MonChipNames.Length];
            for (int i = 0; i < monChips.Length; i++)
            {
                int idx = i;
                GradButton ch = new GradButton();
                ch.Pill = true;
                ch.Height = UI.D(30);
                ch.Font = UI.F(9f, FontStyle.Bold);
                ch.Top = UI.D(88);
                ch.Click += delegate { ToggleMonFilter(idx); };
                monChips[i] = ch;
                header.Controls.Add(ch);
                RefreshChip(i);
            }
            Loc.Changed += LayoutChips;
            LayoutChips();
            pageMon.Controls.Add(header);

            monHost = new ScrollHost();
            monHost.Dock = DockStyle.Fill;
            monHost.BackColor = Color.Transparent;
            pageMon.Controls.Add(monHost);
            monHost.BringToFront();

            monCpuCard = MakeMonCard("Процессор", out monCpuVal, out gCpu);
            monCpuInfo = MonLine(monCpuCard);
            monCpuFreq = MonLine(monCpuCard);
            monCpuTemp = MonLine(monCpuCard);
            monCpuInfo.Text = "Потоков: " + Environment.ProcessorCount.ToString();

            monMemCard = MakeMonCard("Оперативная память", out monMemVal, out gMem);
            monMemInfo = MonLine(monMemCard);
            monMemFreq = MonLine(monMemCard);

            monGpuCard = MakeMonCard("Видеокарта", out monGpuVal, out gGpu);
            monGpuName = MonLine(monGpuCard);
            monGpuInfo = MonLine(monGpuCard);
            monGpuLoad = MonLine(monGpuCard);
            monGpuTemp = MonLine(monGpuCard);
            monGpuNameFull = "Считываю...";
            monGpuVal.Text = "—";

            monHost.Controls.Add(monCpuCard);
            monHost.Controls.Add(monMemCard);
            monHost.Controls.Add(monGpuCard);
            monHost.Resize += delegate { LayoutMon(); };
            LayoutMon();

            monTimer = new System.Windows.Forms.Timer();
            monTimer.Interval = 1000;
            monTimer.Tick += delegate { MonTick(); };
            pageMon.Visible = false;
        }

        GradientPanel MakeMonCard(string title, out Label val, out LineGraph graph)
        {
            GradientPanel c = MakeCard(title, "");
            val = MakeLabel("0 %", 28f, FontStyle.Bold, CAccent);
            val.Left = UI.D(20); val.Top = UI.D(44);
            graph = new LineGraph();
            graph.Left = UI.D(20); graph.Height = UI.D(110);
            graph.BackColor = Theme.C(19);
            graph.Line = CAccent;
            graph.Grid = CLine;
            c.Controls.Add(val);
            c.Controls.Add(graph);
            return c;
        }

        Label MonLine(GradientPanel c)
        {
            Label l = MakeLabel("", 10f, FontStyle.Regular, CMuted);
            l.Left = UI.D(22);
            c.Controls.Add(l);
            return l;
        }

        static bool MonOn(int i) { return Settings.Mon[i] == '1'; }

        void ToggleMonFilter(int i)
        {
            char[] a = Settings.Mon.ToCharArray();
            a[i] = a[i] == '1' ? '0' : '1';
            Settings.Mon = new string(a);
            Settings.Save();
            RefreshChip(i);
            LayoutChips();
            LayoutMon();
        }

        void RefreshChip(int i)
        {
            GradButton b = monChips[i];
            bool on = MonOn(i);
            b.Text = (on ? "✓  " : "") + MonChipNames[i];
            if (on) { b.C1 = Theme.C(12); b.C2 = Theme.C(13); b.ForeColor = Theme.C(14); b.Outline = Color.Empty; }
            else { b.C1 = Theme.C(15); b.C2 = Theme.C(16); b.ForeColor = CText; b.Outline = Theme.C(17); }
            b.Invalidate();
        }

        void LayoutChips()
        {
            if (monChips == null) return;
            int x = monFilterLbl.Left + monFilterLbl.Width + UI.D(12);
            int w = 0;
            for (int i = 0; i < monChips.Length; i++)
                w = Math.Max(w, TextRenderer.MeasureText("✓  " + Loc.T(MonChipNames[i]), monChips[i].Font).Width + UI.D(34));
            for (int i = 0; i < monChips.Length; i++)
            {
                monChips[i].Left = x;
                monChips[i].Width = w;
                x += w + UI.D(8);
            }
        }

        static string FitText(string t, Font f, int maxW)
        {
            if (string.IsNullOrEmpty(t) || maxW < 40) return t;
            if (TextRenderer.MeasureText(t, f).Width <= maxW) return t;
            int n = t.Length;
            while (n > 1 && TextRenderer.MeasureText(t.Substring(0, n) + "…", f).Width > maxW) n--;
            return t.Substring(0, n) + "…";
        }

        string monGpuNameFull = "";

        void LayoutMon()
        {
            if (monHost == null || monCpuCard == null) return;
            int y0 = monHost.AutoScrollPosition.Y;
            int gap = UI.D(16);
            int total = monHost.ClientSize.Width - UI.D(64);

            List<GradientPanel> vis = new List<GradientPanel>();
            monCpuCard.Visible = MonOn(0); if (MonOn(0)) vis.Add(monCpuCard);
            monMemCard.Visible = MonOn(1); if (MonOn(1)) vis.Add(monMemCard);
            monGpuCard.Visible = MonOn(2); if (MonOn(2)) vis.Add(monGpuCard);
            int cols = Math.Max(1, vis.Count);
            int w = Math.Max(UI.D(200), (total - gap * (cols - 1)) / cols);

            int ly = UI.D(98), lh = UI.D(22);
            monCpuInfo.Top = ly;
            monCpuFreq.Top = ly + lh;
            monCpuTemp.Top = ly + 2 * lh;
            monMemInfo.Top = ly;
            monMemFreq.Top = ly + lh;
            monGpuName.Text = FitText(monGpuNameFull, monGpuName.Font, w - UI.D(44));
            monGpuName.Top = ly;
            monGpuInfo.Top = ly + lh;
            bool hasLoad = monGpuLoad.Text.Length > 0;
            monGpuLoad.Visible = hasLoad;
            monGpuLoad.Top = ly + 2 * lh;
            monGpuTemp.Top = ly + 3 * lh;

            int gy = ly + 4 * lh + UI.D(8);
            LineGraph[] gs = { gCpu, gMem, gGpu };
            foreach (LineGraph g in gs) { g.Top = gy; g.Width = w - UI.D(40); }
            int h = gy + gCpu.Height + UI.D(20);

            int rowTop = y0 + UI.D(4);
            for (int i = 0; i < vis.Count; i++)
            {
                vis[i].Left = UI.D(32) + i * (w + gap);
                vis[i].Top = rowTop;
                vis[i].Width = w;
                vis[i].Height = h;
            }
            monHost.AutoScrollMinSize = new Size(cols * w + (cols - 1) * gap + UI.D(64), h + UI.D(16));
        }

        void MonTick()
        {
            int cpu = SysMon.Cpu();
            double used, total;
            int pct;
            SysMon.Mem(out used, out total, out pct);
            monCpuVal.Text = cpu.ToString() + " %";
            gCpu.Push(cpu);
            monMemVal.Text = pct.ToString() + " %";
            monMemInfo.Text = "Занято " + used.ToString("0.0") + " из " + total.ToString("0.0") + " ГБ";
            gMem.Push(pct);
            if (monVramPct >= 0) gGpu.Push((int)Math.Round(monVramPct));
            if (monTick++ % 2 == 0 && !monSlowBusy)
            {
                bool needCpu = MonOn(0), needRam = MonOn(1), needGpu = MonOn(2);
                if (!needCpu && !needRam && !needGpu) return;
                monSlowBusy = true;
                ThreadPool.QueueUserWorkItem(delegate {
                    SysMon.MonSlow r = null;
                    try { r = SysMon.Slow(needCpu, needRam, needGpu); } catch { }
                    try
                    {
                        BeginInvoke(new MethodInvoker(delegate {
                            if (r != null) ApplyMonSlow(r, needCpu, needRam, needGpu);
                            monSlowBusy = false;
                        }));
                    }
                    catch { monSlowBusy = false; }
                });
            }
        }

        static string TempText(double t)
        {
            return "Температура: " + (t > -999 ? t.ToString("0") + " °C" : "н/д");
        }

        void ApplyMonSlow(SysMon.MonSlow r, bool cpu, bool ram, bool gpu)
        {
            if (ram) monMemFreq.Text = "Частота: " + (r.RamMhz > 0 ? r.RamMhz.ToString("0") + " МГц" : "н/д");
            if (cpu)
            {
                monCpuFreq.Text = "Частота: " + (r.CpuMhz > 0 ? (r.CpuMhz / 1000.0).ToString("0.00") + " ГГц" : "н/д");
                monCpuTemp.Text = TempText(r.CpuTemp) + (r.CpuTemp <= -999 && CpuSensor.Status.Length > 0 ? " (" + CpuSensor.Status + ")" : "");
            }
            if (gpu)
            {
                monGpuNameFull = r.GpuName.Length > 0 ? r.GpuName : "н/д";
                if (r.VramUsedMb >= 0 && r.VramTotalMb > 0)
                {
                    monVramPct = Math.Max(0, Math.Min(100, r.VramUsedMb * 100.0 / r.VramTotalMb));
                    monGpuVal.Text = Math.Round(monVramPct).ToString() + " %";
                    monGpuInfo.Text = "Видеопамять: " + (r.VramUsedMb / 1024.0).ToString("0.0") + "/" + (r.VramTotalMb / 1024.0).ToString("0.0") + " ГБ";
                }
                else if (r.VramUsedMb >= 0)
                {
                    monVramPct = -1;
                    monGpuVal.Text = "—";
                    monGpuInfo.Text = "Видеопамять: " + (r.VramUsedMb / 1024.0).ToString("0.0") + " ГБ";
                }
                else
                {
                    monVramPct = -1;
                    monGpuVal.Text = "—";
                    monGpuInfo.Text = "Видеопамять: н/д";
                }
                monGpuLoad.Text = r.GpuLoad >= 0 ? "Загрузка GPU: " + r.GpuLoad.ToString() + " %" : "";
                monGpuTemp.Text = TempText(r.GpuTemp);
            }
            LayoutMon();
        }

        static readonly string[] Jokes = {
            "Будим хомяков в системном блоке...",
            "Протираем пыль с процессора...",
            "Ищем носок, потерянный в реестре...",
            "Спрашиваем у кота, что у вас под капотом...",
            "Завариваем чай, пока Windows думает...",
            "Пересчитываем мегагерцы по головам...",
            "Уговариваем Windows поделиться секретами...",
            "Греем биты до комнатной температуры..."
        };
        static Random jokeRnd = new Random();
        static int jokeLast = -1;

        static string Joke()
        {
            int i;
            do { i = jokeRnd.Next(Jokes.Length); } while (i == jokeLast && Jokes.Length > 1);
            jokeLast = i;
            return Jokes[i];
        }

        Label MakePill(string text)
        {
            Pill p = new Pill();
            p.Font = UI.F(10.5f, FontStyle.Regular);
            p.ForeColor = CText;
            p.Text = text;
            return p;
        }

        GradientPanel toast;
        Label toastTitle, toastBody;
        System.Windows.Forms.Timer toastTimer;

        void BuildToast()
        {
            toast = new GradientPanel();
            toast.C1 = CCard1; toast.C2 = CCard2; toast.Angle = 0f;
            toast.Width = UI.D(360); toast.Height = UI.D(130);
            toast.Visible = false;
            toast.Cursor = Cursors.Hand;
            toast.Paint += delegate(object o, PaintEventArgs e) {
                using (Pen pen = new Pen(CAccent))
                    e.Graphics.DrawRectangle(pen, 0, 0, toast.Width - 1, toast.Height - 1);
            };
            toastTitle = MakeLabel("", 12f, FontStyle.Bold, CStrong);
            toastTitle.Left = UI.D(18); toastTitle.Top = UI.D(14);
            toastBody = MakeLabel("", 10f, FontStyle.Regular, CText);
            toastBody.Left = UI.D(18); toastBody.Top = UI.D(46);
            toastBody.MaximumSize = new Size(UI.D(320), 0);
            Label x = MakeLabel("×", 14f, FontStyle.Regular, CMuted);
            x.Left = toast.Width - UI.D(30); x.Top = UI.D(8);
            toast.Controls.Add(toastTitle);
            toast.Controls.Add(toastBody);
            toast.Controls.Add(x);
            EventHandler hide = delegate { toast.Visible = false; toastTimer.Stop(); };
            toast.Click += hide; toastTitle.Click += hide; toastBody.Click += hide; x.Click += hide;
            content.Controls.Add(toast);
            content.Resize += delegate { PlaceToast(); };
            toastTimer = new System.Windows.Forms.Timer();
            toastTimer.Interval = 10000;
            toastTimer.Tick += hide;
        }

        void PlaceToast()
        {
            if (toast == null) return;
            toast.Left = Math.Max(0, content.ClientSize.Width - toast.Width - UI.D(24));
            toast.Top = Math.Max(0, content.ClientSize.Height - toast.Height - UI.D(16));
        }

        void ShowToast(string title, string body)
        {
            if (toast == null) return;
            toastTitle.Text = title;
            toastBody.Text = body;
            toast.Height = toastBody.Top + toastBody.GetPreferredSize(new Size(UI.D(320), 0)).Height + UI.D(18);
            PlaceToast();
            toast.Visible = true;
            toast.BringToFront();
            toastTimer.Stop();
            toastTimer.Start();
        }

        [DllImport("user32.dll")]
        static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
        [DllImport("user32.dll")]
        static extern bool UnregisterHotKey(IntPtr h, int id);

        const int HotId = 0x5042;
        const int ScrHotId = 0x5043;
        const int QuickHotId = 0x5044;
        bool scrHotFail, quickHotFail;
        bool hotkeyFail;
        OverlayForm overlay;
        System.Windows.Forms.Timer ovTimer;
        SysMon.MonSlow ovSlow;
        bool ovBusy;
        int ovTick;
        System.Diagnostics.Stopwatch ovSw = new System.Diagnostics.Stopwatch();
        bool ovFpsOk;

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            hotkeyFail = !RegisterHotKey(Handle, HotId, (uint)Settings.OvHotMod | 0x4000, (uint)Settings.OvHotKey);
            scrHotFail = Settings.ScrHotKey != 0 && !RegisterHotKey(Handle, ScrHotId, (uint)Settings.ScrHotMod | 0x4000, (uint)Settings.ScrHotKey);
            quickHotFail = Settings.QuickHotKey != 0 && !RegisterHotKey(Handle, QuickHotId, (uint)Settings.QuickHotMod | 0x4000, (uint)Settings.QuickHotKey);
        }

        bool hotCapture;
        int hotTarget;
        GradButton bHot, bHotScr, bHotQuick;

        static string HotName(int mod, int vk)
        {
            if (vk == 0) return Loc.T("Не задано");
            string r = "";
            if ((mod & 2) != 0) r += "Ctrl + ";
            if ((mod & 1) != 0) r += "Alt + ";
            if ((mod & 4) != 0) r += "Shift + ";
            Keys k = (Keys)vk;
            string n = k.ToString();
            if (k >= Keys.D0 && k <= Keys.D9) n = ((int)k - (int)Keys.D0).ToString();
            else if (k == Keys.Return) n = "Enter";
            return r + n;
        }

        void RefreshHotBtn()
        {
            if (bHot != null)
                bHot.Text = (hotCapture && hotTarget == 0) ? "Нажмите сочетание…" : HotName(Settings.OvHotMod, Settings.OvHotKey);
            if (bHotScr != null)
                bHotScr.Text = (hotCapture && hotTarget == 1) ? "Нажмите сочетание…" : HotName(Settings.ScrHotMod, Settings.ScrHotKey);
            if (bHotQuick != null)
                bHotQuick.Text = (hotCapture && hotTarget == 2) ? "Нажмите сочетание…" : HotName(Settings.QuickHotMod, Settings.QuickHotKey);
        }

        void EndHotCapture()
        {
            hotCapture = false;
            RefreshHotBtn();
        }

        int HotMod(int t) { return t == 0 ? Settings.OvHotMod : (t == 1 ? Settings.ScrHotMod : Settings.QuickHotMod); }
        int HotKey(int t) { return t == 0 ? Settings.OvHotKey : (t == 1 ? Settings.ScrHotKey : Settings.QuickHotKey); }
        int HotIdOf(int t) { return t == 0 ? HotId : (t == 1 ? ScrHotId : QuickHotId); }

        void SetHot(int t, int mod, int vk)
        {
            if (t == 0) { Settings.OvHotMod = mod; Settings.OvHotKey = vk; hotkeyFail = false; }
            else if (t == 1) { Settings.ScrHotMod = mod; Settings.ScrHotKey = vk; scrHotFail = false; }
            else { Settings.QuickHotMod = mod; Settings.QuickHotKey = vk; quickHotFail = false; }
        }

        void ApplyHotkey(int mod, int vk) { ApplyHot(0, mod, vk); }

        void ApplyHot(int t, int mod, int vk)
        {
            if (vk == 0)
            {
                try { UnregisterHotKey(Handle, HotIdOf(t)); } catch { }
                SetHot(t, 0, 0);
                SaveLater();
                RefreshHotBtn();
                return;
            }
            for (int o = 0; o < 3; o++)
            {
                if (o != t && HotMod(o) == mod && HotKey(o) == vk)
                {
                    ShowToast(Loc.T("Горячая клавиша:"), Loc.T("Сочетание уже используется для другой функции."));
                    RefreshHotBtn();
                    return;
                }
            }
            int om = HotMod(t), ok = HotKey(t), id = HotIdOf(t);
            try { UnregisterHotKey(Handle, id); } catch { }
            if (RegisterHotKey(Handle, id, (uint)mod | 0x4000, (uint)vk))
            {
                SetHot(t, mod, vk);
                SaveLater();
                ShowToast(Loc.T("Горячая клавиша изменена"), HotName(mod, vk));
            }
            else
            {
                try { RegisterHotKey(Handle, id, (uint)om | 0x4000, (uint)ok); } catch { }
                ShowToast(Loc.T("Горячая клавиша:"), Loc.T("Сочетание занято другой программой."));
            }
            RefreshHotBtn();
        }

        bool capBusy;

        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr h, int cmd);

        bool HideForCapture()
        {
            for (int w = 0; w < 2; w++) { Application.DoEvents(); Thread.Sleep(30); }
            return false;
        }

        NotifyIcon tray;
        bool reallyExit, trayHintShown;
        ContextMenuStrip trayMenu;

        void RestoreFromTray()
        {
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
            Invalidate(true);
        }

        void BuildTray()
        {
            tray = new NotifyIcon();
            try { tray.Icon = Icon ?? SystemIcons.Application; } catch { tray.Icon = SystemIcons.Application; }
            tray.Text = "PC Boost";
            tray.DoubleClick += delegate { RestoreFromTray(); };
            BuildTrayMenu();
            tray.Visible = true;
            Loc.Changed += BuildTrayMenu;
        }

        void StyleTrayItems(ToolStripItemCollection items, Font bold)
        {
            foreach (ToolStripItem it in items)
            {
                it.Padding = new Padding(UI.D(8), UI.D(5), UI.D(8), UI.D(5));
                if (it.Font.Bold) it.Font = UI.F(10f, FontStyle.Bold);
                ToolStripMenuItem mi = it as ToolStripMenuItem;
                if (mi != null && mi.HasDropDownItems)
                {
                    ToolStripDropDownMenu dd = mi.DropDown as ToolStripDropDownMenu;
                    if (dd != null) StyleTrayDrop(dd);
                    StyleTrayItems(mi.DropDownItems, bold);
                }
            }
        }

        void StyleTrayDrop(ToolStripDropDownMenu dd)
        {
            dd.Renderer = new TrayRenderer();
            dd.ShowImageMargin = false;
            dd.ShowCheckMargin = true;
            dd.Font = UI.F(10f, FontStyle.Regular);
            dd.BackColor = Theme.C(1);
            dd.ForeColor = Theme.C(8);
            dd.Padding = new Padding(UI.D(4));
            dd.SizeChanged += delegate {
                if (dd.Width < 4 || dd.Height < 4) return;
                try { using (GraphicsPath gp = UI.Round(new Rectangle(0, 0, dd.Width, dd.Height), UI.D(16))) dd.Region = new Region(gp); } catch { }
            };
        }

        void StyleTray(ContextMenuStrip m)
        {
            StyleTrayDrop(m);
            StyleTrayItems(m.Items, null);
        }

        void BuildTrayMenu()
        {
            if (tray == null) return;
            ContextMenuStrip m = new ContextMenuStrip();
            m.BackColor = Theme.C(1);
            m.ForeColor = Theme.C(8);
            ToolStripMenuItem open = new ToolStripMenuItem(Loc.T("Открыть PC Boost"));
            open.Font = new Font(open.Font, FontStyle.Bold);
            open.Click += delegate { RestoreFromTray(); };
            m.Items.Add(open);
            ToolStripMenuItem ovItem = new ToolStripMenuItem(Loc.T("Показывать оверлей"));
            ovItem.CheckOnClick = false;
            ovItem.Checked = OverlayOn;
            ovItem.Click += delegate { ToggleOverlay(); };
            m.Items.Add(ovItem);
            m.Opening += delegate { ovItem.Checked = OverlayOn; };
            ToolStripMenuItem a1 = new ToolStripMenuItem(Loc.T("Скриншот области"));
            a1.Click += delegate { BeginInvoke(new MethodInvoker(delegate { StartCapture(); })); };
            m.Items.Add(a1);
            ToolStripMenuItem a2 = new ToolStripMenuItem(Loc.T("Быстрый снимок"));
            a2.Click += delegate { BeginInvoke(new MethodInvoker(delegate { QuickCapture(); })); };
            m.Items.Add(a2);
            m.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem sub = new ToolStripMenuItem(Loc.T("При закрытии окна"));
            string[] names = { "Спрашивать", "Сворачивать в трей", "Закрывать программу" };
            for (int i = 0; i < names.Length; i++)
            {
                int ai = i;
                ToolStripMenuItem it = new ToolStripMenuItem(Loc.T(names[i]));
                it.Checked = Settings.CloseAction == i;
                it.Click += delegate { Settings.CloseAction = ai; Settings.Save(); BuildTrayMenu(); };
                sub.DropDownItems.Add(it);
            }
            m.Items.Add(sub);
            m.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem ab = new ToolStripMenuItem(Loc.T("О программе"));
            ab.Click += delegate { BeginInvoke(new MethodInvoker(delegate { RestoreFromTray(); AboutDialog.Show(this); })); };
            m.Items.Add(ab);
            ToolStripMenuItem ex = new ToolStripMenuItem(Loc.T("Выход"));
            ex.Click += delegate { reallyExit = true; Close(); };
            m.Items.Add(ex);
            StyleTray(m);
            ContextMenuStrip old = trayMenu;
            trayMenu = m;
            tray.ContextMenuStrip = m;
            if (old != null) old.Dispose();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                int act = Settings.CloseAction;
                if (act == 0)
                {
                    bool remember;
                    int r = CloseDialog.Ask(this, out remember);
                    if (r == 0) { e.Cancel = true; return; }
                    act = r;
                    if (remember)
                    {
                        Settings.CloseAction = r;
                        Settings.Save();
                        BuildTrayMenu();
                    }
                }
                if (act == 1)
                {
                    e.Cancel = true;
                    Hide();
                    if (!trayHintShown && tray != null)
                    {
                        trayHintShown = true;
                        try { tray.ShowBalloonTip(2500, "PC Boost", Loc.T("Программа продолжает работать в трее."), ToolTipIcon.Info); } catch { }
                    }
                    return;
                }
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            try
            {
                if (tray != null) { tray.Visible = false; tray.Dispose(); tray = null; }
            }
            catch { }
            base.OnFormClosed(e);
        }

        void RestoreAfterCapture()
        {
            ShowWindow(Handle, 8);
            Invalidate(true);
        }

        void CaptureError(Exception ex)
        {
            string msg = ex.GetType().Name + ": " + ex.Message;
            try { AppendLog("Скриншот: " + msg); } catch { }
            try { File.AppendAllText(Path.Combine(Setup.DataDir, "error.log"), DateTime.Now.ToString("s") + " screenshot " + ex.ToString() + "\r\n"); } catch { }
            try { ShowToast("Скриншот", msg); } catch { }
        }

        void StartCapture()
        {
            if (capBusy) return;
            capBusy = true;
            Bitmap shot = null;
            bool hidden = false;
            string result = null, resultPath = null;
            try
            {
                hidden = HideForCapture();
                Rectangle vs = SystemInformation.VirtualScreen;
                shot = new Bitmap(vs.Width, vs.Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                using (Graphics g = Graphics.FromImage(shot))
                    g.CopyFromScreen(vs.Location, Point.Empty, vs.Size, CopyPixelOperation.SourceCopy);
                using (SnipForm sf = new SnipForm(shot, vs))
                {
                    if (sf.ShowDialog() == DialogResult.OK) { result = sf.ResultMsg; resultPath = sf.ResultPath; }
                }
            }
            catch (Exception ex) { CaptureError(ex); }
            finally
            {
                if (shot != null) shot.Dispose();
                if (hidden) RestoreAfterCapture();
                capBusy = false;
            }
            if (!string.IsNullOrEmpty(result))
            {
                AppendLog(result);
                NotifyToast.Popup(Loc.T("Скриншот"), result, resultPath);
            }
        }

        void QuickCapture()
        {
            if (capBusy) return;
            capBusy = true;
            Bitmap shot = null;
            bool hidden = false;
            string result = null, savedPath = null;
            try
            {
                hidden = HideForCapture();
                Rectangle sb = Screen.FromPoint(Cursor.Position).Bounds;
                shot = new Bitmap(sb.Width, sb.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                using (Graphics g = Graphics.FromImage(shot))
                    g.CopyFromScreen(sb.Location, Point.Empty, sb.Size, CopyPixelOperation.SourceCopy);
                if (hidden) { RestoreAfterCapture(); hidden = false; }
                string path = ShotOps.UniquePath();
                File.WriteAllBytes(path, ShotOps.EncodeFmt(shot, Settings.ScrFmt));
                try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
                savedPath = path;
                result = path;
            }
            catch (Exception ex) { CaptureError(ex); }
            finally
            {
                if (shot != null) shot.Dispose();
                if (hidden) RestoreAfterCapture();
                capBusy = false;
            }
            if (result != null)
            {
                AppendLog(Loc.T("Сохранено: ") + result);
                NotifyToast.Popup(Loc.T("Скриншот сохранён"), result, savedPath);
            }
        }

        Panel pageScr;
        ScrollHost scrHost;
        NavItem navScr;
        List<Control> scrItems = new List<Control>();
        GradButton[] scrFmtBtns, scrPdfBtns, scrQBtns;
        GradButton bScrDir;

        TextBox MakeTb(string val, bool pass)
        {
            TextBox t = new TextBox();
            t.BorderStyle = BorderStyle.FixedSingle;
            t.BackColor = Theme.C(19);
            t.ForeColor = CText;
            t.Font = UI.F(10f, FontStyle.Regular);
            t.UseSystemPasswordChar = pass;
            t.Text = val ?? "";
            return t;
        }

        Panel TbRow(string label, TextBox tb, string tip)
        {
            Panel r = new Panel();
            r.Height = UI.D(44);
            r.BackColor = Color.Transparent;
            Label l = MakeLabel(label, 10.5f, FontStyle.Bold, CText);
            l.Left = UI.D(4); l.Top = UI.D(11);
            tb.Left = UI.D(244); tb.Top = UI.D(8);
            tb.Width = UI.D(420);
            r.Controls.Add(l);
            InfoIcon ii = new InfoIcon(tip);
            ii.Left = UI.D(212); ii.Top = UI.D(11);
            r.Controls.Add(ii);
            r.Controls.Add(tb);
            r.Resize += delegate { tb.Width = Math.Max(UI.D(200), r.Width - tb.Left - UI.D(8)); };
            return r;
        }

        void RefreshScrOpts()
        {
            if (scrPdfBtns != null) for (int i = 0; i < scrPdfBtns.Length; i++) SetChipStyle(scrPdfBtns[i], Settings.ScrPdfA4 == i);
            if (scrQBtns != null) for (int i = 0; i < scrQBtns.Length; i++) SetChipStyle(scrQBtns[i], Settings.ScrQ == i);
        }

        Panel ChipRow(string label, string[] names, int w, GradButton[] store, Func<int> get, Action<int> set)
        {
            Panel row = new Panel();
            row.Height = UI.D(44);
            row.BackColor = Color.Transparent;
            Label l = MakeLabel(label, 10.5f, FontStyle.Bold, CText);
            l.Left = UI.D(4); l.Top = UI.D(11);
            row.Controls.Add(l);
            for (int i = 0; i < names.Length; i++)
            {
                int ci = i;
                GradButton b = new GradButton();
                b.Pill = true;
                b.Text = names[i];
                b.Height = UI.D(32);
                b.Width = UI.D(w);
                b.Font = UI.F(9f, FontStyle.Bold);
                b.Left = UI.D(200) + i * UI.D(w + 8); b.Top = UI.D(6);
                b.Click += delegate { set(ci); SaveLater(); RefreshScrOpts(); };
                store[i] = b;
                row.Controls.Add(b);
            }
            return row;
        }

        void RefreshScrFmt()
        {
            if (scrFmtBtns == null) return;
            for (int i = 0; i < scrFmtBtns.Length; i++) SetChipStyle(scrFmtBtns[i], Settings.ScrFmt == i);
        }

        void BuildScrPage()
        {
            pageScr = new Panel();
            pageScr.Dock = DockStyle.Fill;
            pageScr.BackColor = Color.Transparent;
            content.Controls.Add(pageScr);

            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = UI.D(92);
            header.BackColor = Color.Transparent;
            Label t = MakeLabel("Скриншот", 20f, FontStyle.Bold, CStrong);
            t.Left = UI.D(32); t.Top = UI.D(14);
            Label sub = MakeLabel("Выделите область: рисуйте, сохраняйте, печатайте и отправляйте прямо на снимке.", 10.5f, FontStyle.Regular, CMuted);
            sub.Left = UI.D(34); sub.Top = UI.D(54);
            header.Controls.Add(t);
            header.Controls.Add(sub);
            pageScr.Controls.Add(header);

            scrHost = new ScrollHost();
            scrHost.UseSnapshot = true;
            scrHost.Dock = DockStyle.Fill;
            scrHost.BackColor = Color.Transparent;
            pageScr.Controls.Add(scrHost);
            scrHost.BringToFront();
            scrHost.Resize += delegate { LayoutScr(); };

            Panel hot = new Panel();
            hot.Height = UI.D(44);
            hot.BackColor = Color.Transparent;
            Label hl = MakeLabel("Снимок области:", 10.5f, FontStyle.Bold, CText);
            hl.Left = UI.D(4); hl.Top = UI.D(11);
            bHotScr = MakeBtn("", 0);
            bHotScr.Width = UI.D(260); bHotScr.Left = UI.D(200); bHotScr.Top = UI.D(2);
            bHotScr.Click += delegate { hotTarget = 1; hotCapture = true; RefreshHotBtn(); };
            bHotScr.LostFocus += delegate { if (hotCapture && hotTarget == 1) EndHotCapture(); };
            GradButton bHotScrReset = MakeBtn("Сбросить", 0);
            bHotScrReset.Width = UI.D(150); bHotScrReset.Left = UI.D(470); bHotScrReset.Top = UI.D(2);
            bHotScrReset.Click += delegate { hotCapture = false; ApplyHot(1, 0, 0); };
            hot.Controls.Add(hl);
            hot.Controls.Add(bHotScr);
            hot.Controls.Add(bHotScrReset);
            scrItems.Add(hot);

            Panel hot2 = new Panel();
            hot2.Height = UI.D(44);
            hot2.BackColor = Color.Transparent;
            Label hl2 = MakeLabel("Быстрый снимок:", 10.5f, FontStyle.Bold, CText);
            hl2.Left = UI.D(4); hl2.Top = UI.D(11);
            bHotQuick = MakeBtn("", 0);
            bHotQuick.Width = UI.D(260); bHotQuick.Left = UI.D(200); bHotQuick.Top = UI.D(2);
            bHotQuick.Click += delegate { hotTarget = 2; hotCapture = true; RefreshHotBtn(); };
            bHotQuick.LostFocus += delegate { if (hotCapture && hotTarget == 2) EndHotCapture(); };
            GradButton bHotQuickReset = MakeBtn("Сбросить", 0);
            bHotQuickReset.Width = UI.D(150); bHotQuickReset.Left = UI.D(470); bHotQuickReset.Top = UI.D(2);
            bHotQuickReset.Click += delegate { hotCapture = false; ApplyHot(2, 0, 0); };
            hot2.Controls.Add(hl2);
            hot2.Controls.Add(bHotQuick);
            hot2.Controls.Add(bHotQuickReset);
            scrItems.Add(hot2);

            Label hint = MakeLabel("Быстрый снимок сразу сохраняет весь экран в папку, без окон. Backspace при выборе сочетания очищает бинд.", 9.5f, FontStyle.Regular, CMuted);
            scrItems.Add(hint);
            RefreshHotBtn();

            scrItems.Add(OvHeading("СОХРАНЕНИЕ"));

            Panel dir = new Panel();
            dir.Height = UI.D(44);
            dir.BackColor = Color.Transparent;
            Label dl = MakeLabel("Папка:", 10.5f, FontStyle.Bold, CText);
            dl.Left = UI.D(4); dl.Top = UI.D(11);
            bScrDir = MakeBtn(Settings.ScrFolder(), 0);
            bScrDir.Width = UI.D(520); bScrDir.Left = UI.D(200); bScrDir.Top = UI.D(2);
            bScrDir.Click += delegate {
                using (FolderBrowserDialog fd = new FolderBrowserDialog())
                {
                    fd.SelectedPath = Settings.ScrFolder();
                    if (fd.ShowDialog(this) == DialogResult.OK)
                    {
                        Settings.ScrDir = fd.SelectedPath;
                        bScrDir.Text = fd.SelectedPath;
                        SaveLater();
                    }
                }
            };
            dir.Controls.Add(dl);
            dir.Controls.Add(bScrDir);
            scrItems.Add(dir);

            Panel fmt = new Panel();
            fmt.Height = UI.D(44);
            fmt.BackColor = Color.Transparent;
            Label fl = MakeLabel("Формат:", 10.5f, FontStyle.Bold, CText);
            fl.Left = UI.D(4); fl.Top = UI.D(11);
            fmt.Controls.Add(fl);
            string[] fn = { "PNG", "JPG", "PDF" };
            scrFmtBtns = new GradButton[3];
            for (int i = 0; i < 3; i++)
            {
                int fi = i;
                GradButton fb = new GradButton();
                fb.Pill = true;
                fb.Text = fn[i];
                fb.Height = UI.D(32);
                fb.Width = UI.D(90);
                fb.Font = UI.F(9f, FontStyle.Bold);
                fb.Left = UI.D(200) + i * UI.D(98); fb.Top = UI.D(6);
                fb.Click += delegate { Settings.ScrFmt = fi; SaveLater(); RefreshScrFmt(); };
                scrFmtBtns[i] = fb;
                fmt.Controls.Add(fb);
            }
            RefreshScrFmt();
            scrItems.Add(fmt);

            scrPdfBtns = new GradButton[2];
            scrItems.Add(ChipRow("Страница PDF:", new string[] { "По размеру снимка", "A4" }, 170, scrPdfBtns, delegate { return Settings.ScrPdfA4; }, delegate(int v) { Settings.ScrPdfA4 = v; }));
            scrQBtns = new GradButton[3];
            scrItems.Add(ChipRow("Качество JPG и PDF:", new string[] { "Высокое", "Среднее", "Низкое" }, 110, scrQBtns, delegate { return Settings.ScrQ; }, delegate(int v) { Settings.ScrQ = v; }));
            RefreshScrOpts();

            scrItems.Add(OvHeading("ОТПРАВКА"));

            TextBox tbDc = MakeTb(Settings.ScrDiscord, true);
            tbDc.TextChanged += delegate { Settings.ScrDiscord = tbDc.Text.Trim(); SaveLater(); };
            scrItems.Add(TbRow("Вебхук Discord:", tbDc, "Как получить вебхук Discord:\n1. Откройте сервер → Настройки сервера → Интеграции → Вебхуки.\n2. Нажмите «Новый вебхук» («Создать вебхук»).\n3. Выберите канал, куда будут приходить снимки.\n4. Нажмите «Копировать URL вебхука» и вставьте сюда.\nНужно право «Управление вебхуками»."));
            TextBox tbTok = MakeTb(Settings.ScrTgToken, true);
            tbTok.TextChanged += delegate { Settings.ScrTgToken = tbTok.Text.Trim(); SaveLater(); };
            scrItems.Add(TbRow("Токен бота Telegram:", tbTok, "Как получить токен бота Telegram:\n1. В Telegram откройте @BotFather.\n2. Отправьте команду /newbot.\n3. Введите имя бота и его логин (должен заканчиваться на bot).\n4. BotFather пришлёт токен вида 123456789:AAH... — вставьте его сюда.\nНикому не показывайте токен."));
            TextBox tbChat = MakeTb(Settings.ScrTgChat, false);
            tbChat.TextChanged += delegate { Settings.ScrTgChat = tbChat.Text.Trim(); SaveLater(); };
            scrItems.Add(TbRow("ID чата Telegram:", tbChat, "Как узнать ID чата:\n1. Откройте своего бота, нажмите «Старт» и отправьте ему любое сообщение.\n2. В браузере откройте адрес\nhttps://api.telegram.org/bot<ТОКЕН>/getUpdates\n(вместо <ТОКЕН> подставьте токен бота).\n3. Найдите в ответе \"chat\":{\"id\": ... } — это число и есть ID.\nДля группы или канала добавьте бота в чат (в канале — администратором),\nнапишите там сообщение и найдите ID так же. У групп он отрицательный."));

            Label note = MakeLabel("Данные для отправки хранятся на этом ПК в зашифрованном виде.", 9.5f, FontStyle.Regular, CMuted);
            scrItems.Add(note);

            foreach (Control c in scrItems) scrHost.Controls.Add(c);
            Loc.Changed += LayoutScr;
            LayoutScr();
            pageScr.Visible = false;
        }

        Panel pagePf;
        ScrollHost pfHost;
        NavItem navPf;
        List<Control> pfItems = new List<Control>();
        PfModeCard[] pfModeCards = new PfModeCard[3];
        GradientPanel pfParamCard, pfInfoCard;
        GradButton[] pfDriveBtns = new GradButton[5];
        Label pfDiskLbl, pfFreeLbl, pfInitLbl, pfMaxLbl, pfNote, pfInfoTitle;
        Label[] pfInfo = new Label[4];
        PfSlider pfSlInit, pfSlMax;
        TextBox pfInit, pfMax;
        PfGauge pfGauge;
        Label pfInitHint, pfMaxHint, pfUnit1, pfUnit2;
        System.Windows.Forms.Timer pfTimer;
        PfBanner pfBanner;
        GradButton pfRec, pfApply, pfReset;
        PageFile.State pfState;
        int pfMode, pfDrive;
        bool pfSync;

        static readonly string[] PfModeNames = { "Авто (рекомендуется)", "Свой размер", "Отключить" };
        static readonly string[] PfModeDesc = {
            "Windows сама выбирает размер файла. Подходит большинству ПК.",
            "Вы задаёте начальный и максимальный размер на выбранном диске.",
            "Не рекомендуется: возможны сбои программ и нет аварийного дампа."
        };

        void BuildPfPage()
        {
            pagePf = new Panel();
            pagePf.Dock = DockStyle.Fill;
            pagePf.BackColor = Color.Transparent;
            content.Controls.Add(pagePf);

            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = UI.D(92);
            header.BackColor = Color.Transparent;
            Label t = MakeLabel("Файл подкачки", 20f, FontStyle.Bold, CStrong);
            t.Left = UI.D(32); t.Top = UI.D(14);
            Label sub = MakeLabel("Выберите режим и размер виртуальной памяти. Изменения вступают в силу после перезагрузки.", 10.5f, FontStyle.Regular, CMuted);
            sub.Left = UI.D(34); sub.Top = UI.D(54);
            header.Controls.Add(t);
            header.Controls.Add(sub);
            pagePf.Controls.Add(header);

            pfHost = new ScrollHost();
            pfHost.UseSnapshot = true;
            pfHost.Dock = DockStyle.Fill;
            pfHost.BackColor = Color.Transparent;
            pagePf.Controls.Add(pfHost);
            pfHost.BringToFront();
            pfHost.Resize += delegate { LayoutPf(); };

            pfItems.Add(OvHeading("РЕЖИМ"));
            Panel modeRow = new Panel();
            modeRow.Height = UI.D(116);
            modeRow.BackColor = Color.Transparent;
            for (int i = 0; i < 3; i++)
            {
                int mi = i;
                PfModeCard mc = new PfModeCard(PfModeNames[i], PfModeDesc[i]);
                mc.Height = UI.D(112);
                mc.Click += delegate { pfMode = mi; PfRefreshUi(); };
                modeRow.Controls.Add(mc);
                pfModeCards[i] = mc;
            }
            modeRow.Resize += delegate {
                int gap = UI.D(12);
                int cw = (modeRow.Width - 2 * gap) / 3;
                for (int k = 0; k < 3; k++) { pfModeCards[k].Left = k * (cw + gap); pfModeCards[k].Top = 0; pfModeCards[k].Width = cw; }
            };
            pfItems.Add(modeRow);

            pfItems.Add(OvHeading("ПАРАМЕТРЫ"));
            pfParamCard = OvCard(UI.D(282));
            pfParamCard.Tag = "L";
            pfDiskLbl = MakeLabel("Диск:", 10.5f, FontStyle.Bold, CText);
            for (int i = 0; i < pfDriveBtns.Length; i++)
            {
                int di = i;
                GradButton db = MakeBtn("", 0);
                db.Height = UI.D(34);
                db.Font = UI.F(9.5f, FontStyle.Bold);
                db.Visible = false;
                db.Click += delegate { pfDrive = di; PfFillFields(); PfRefreshUi(); };
                pfDriveBtns[i] = db;
            }
            pfFreeLbl = MakeLabel("", 9.5f, FontStyle.Regular, CMuted);
            pfInitLbl = MakeLabel("Начальный размер", 10.5f, FontStyle.Bold, CText);
            pfMaxLbl = MakeLabel("Максимальный размер", 10.5f, FontStyle.Bold, CText);
            pfSlInit = new PfSlider();
            pfSlMax = new PfSlider();
            pfInit = MakeTb("", false);
            pfMax = MakeTb("", false);
            pfInit.Width = UI.D(80); pfMax.Width = UI.D(80);
            pfInit.MaxLength = 6; pfMax.MaxLength = 6;
            pfInitHint = MakeLabel("", 9.5f, FontStyle.Regular, CMuted);
            pfMaxHint = MakeLabel("", 9.5f, FontStyle.Regular, CMuted);
            pfUnit1 = MakeLabel("МБ", 10f, FontStyle.Bold, CText);
            pfUnit2 = MakeLabel("МБ", 10f, FontStyle.Bold, CText);
            KeyPressEventHandler digits = delegate(object o, KeyPressEventArgs e) { if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar)) e.Handled = true; };
            pfInit.KeyPress += digits;
            pfMax.KeyPress += digits;
            pfSlInit.ValueChanged += delegate { pfSync = true; pfInit.Text = pfSlInit.Value.ToString(); pfSync = false; PfHints(); };
            pfSlMax.ValueChanged += delegate { pfSync = true; pfMax.Text = pfSlMax.Value.ToString(); pfSync = false; PfHints(); };
            pfInit.TextChanged += delegate { if (!pfSync) pfSlInit.SetSilent(PfNum(pfInit)); PfHints(); };
            pfMax.TextChanged += delegate { if (!pfSync) pfSlMax.SetSilent(PfNum(pfMax)); PfHints(); };
            pfRec = MakeBtn("Рекомендуемый", 0);
            pfRec.Width = UI.D(210); pfRec.Height = UI.D(40);
            pfRec.Click += delegate { PfRecommend(); };
            pfNote = MakeLabel("Параметры размера доступны только в режиме «Свой размер».", 9.5f, FontStyle.Regular, CMuted);
            pfNote.Left = UI.D(23); pfNote.Top = UI.D(26);
            Control[] pc = { pfInitHint, pfMaxHint, pfUnit1, pfUnit2, pfDiskLbl, pfFreeLbl, pfInitLbl, pfMaxLbl, pfSlInit, pfSlMax, pfInit, pfMax, pfRec, pfNote };
            foreach (Control c in pc) pfParamCard.Controls.Add(c);
            foreach (GradButton c in pfDriveBtns) pfParamCard.Controls.Add(c);
            pfParamCard.Resize += delegate { PfPlaceParams(); };
            pfItems.Add(pfParamCard);

            pfInfoCard = OvCard(UI.D(282));
            pfInfoCard.Tag = "R";
            pfInfoTitle = MakeLabel("Сейчас используется", 11.5f, FontStyle.Bold, CStrong);
            pfInfoTitle.Left = UI.D(22); pfInfoTitle.Top = UI.D(16);
            pfGauge = new PfGauge();
            pfGauge.Width = UI.D(120); pfGauge.Height = UI.D(120);
            pfGauge.Top = UI.D(46);
            pfInfoCard.Controls.Add(pfInfoTitle);
            pfInfoCard.Controls.Add(pfGauge);
            for (int i = 0; i < pfInfo.Length; i++)
            {
                pfInfo[i] = new Label();
                pfInfo[i].AutoSize = true;
                pfInfo[i].Font = UI.F(9.5f, FontStyle.Regular);
                pfInfo[i].ForeColor = i == 0 ? CText : CMuted;
                pfInfo[i].BackColor = Color.Transparent;
                pfInfo[i].Left = UI.D(22); pfInfo[i].Top = UI.D(176 + i * 24);
                pfInfoCard.Controls.Add(pfInfo[i]);
            }
            pfInfoCard.Resize += delegate { pfGauge.Left = (pfInfoCard.Width - pfGauge.Width) / 2; };
            pfItems.Add(pfInfoCard);

            pfBanner = new PfBanner("Изменения вступят в силу после перезагрузки Windows.");
            pfItems.Add(pfBanner);

            Panel row = new Panel();
            row.Height = UI.D(52);
            row.BackColor = Color.Transparent;
            pfApply = MakeBtn("Применить", 1);
            pfApply.Width = UI.D(220); pfApply.Left = 0; pfApply.Top = UI.D(4);
            pfApply.Click += delegate { PfApply(); };
            pfReset = MakeBtn("Сбросить", 0);
            pfReset.Width = UI.D(180); pfReset.Left = UI.D(232); pfReset.Top = UI.D(4);
            pfReset.Click += delegate { PfLoad(); };
            row.Controls.Add(pfApply);
            row.Controls.Add(pfReset);
            pfItems.Add(row);

            foreach (Control c in pfItems) pfHost.Controls.Add(c);
            Loc.Changed += LayoutPf;
            Loc.Changed += PfRefreshUi;
            LayoutPf();
            PfPlaceParams();
            pagePf.Visible = false;
        }

        void PfPlaceParams()
        {
            if (pfParamCard == null) return;
            int w = pfParamCard.Width;
            pfDiskLbl.Left = UI.D(22); pfDiskLbl.Top = UI.D(26);
            int nd = pfState == null ? 0 : Math.Min(pfDriveBtns.Length, pfState.Drives.Count);
            int gp = UI.D(6), x0 = UI.D(84);
            int cw = nd > 0 ? Math.Min(UI.D(90), (w - x0 - UI.D(22) - gp * (nd - 1)) / nd) : UI.D(90);
            for (int i = 0; i < pfDriveBtns.Length; i++)
            {
                pfDriveBtns[i].Width = Math.Max(UI.D(40), cw);
                pfDriveBtns[i].Left = x0 + i * (pfDriveBtns[i].Width + gp);
                pfDriveBtns[i].Top = UI.D(20);
            }
            pfFreeLbl.Left = UI.D(23); pfFreeLbl.Top = UI.D(58);
            int tbw = pfInit.Width, ut = UI.D(30);
            int sw = Math.Max(UI.D(120), w - UI.D(22) - tbw - ut - UI.D(14) - UI.D(22));
            int tbx = w - UI.D(22) - ut - tbw;
            pfInitLbl.Left = UI.D(22); pfInitLbl.Top = UI.D(84);
            pfInitHint.Left = UI.D(22) + pfInitLbl.PreferredWidth + UI.D(12); pfInitHint.Top = UI.D(85);
            pfSlInit.Left = UI.D(22); pfSlInit.Top = UI.D(112); pfSlInit.Width = sw;
            pfInit.Left = tbx; pfInit.Top = UI.D(112);
            pfUnit1.Left = tbx + tbw + UI.D(6); pfUnit1.Top = UI.D(114);
            pfMaxLbl.Left = UI.D(22); pfMaxLbl.Top = UI.D(150);
            pfMaxHint.Left = UI.D(22) + pfMaxLbl.PreferredWidth + UI.D(12); pfMaxHint.Top = UI.D(151);
            pfSlMax.Left = UI.D(22); pfSlMax.Top = UI.D(178); pfSlMax.Width = sw;
            pfMax.Left = tbx; pfMax.Top = UI.D(178);
            pfUnit2.Left = tbx + tbw + UI.D(6); pfUnit2.Top = UI.D(180);
            pfRec.Left = UI.D(22); pfRec.Top = UI.D(226);
        }

        void LayoutPf()
        {
            if (pfHost == null || pfItems.Count == 0) return;
            int w = Math.Max(300, pfHost.ClientSize.Width - UI.D(64));
            int gap = UI.D(12);
            int lw = (w - gap) * 60 / 100;
            int y0 = pfHost.AutoScrollPosition.Y;
            int y = y0 + UI.D(4);
            foreach (Control c in pfItems)
            {
                string tg = c.Tag as string;
                if (c is Label) { c.Left = UI.D(34); c.Top = y + UI.D(6); y += UI.D(30); }
                else if (tg == "L") { c.Left = UI.D(32); c.Width = lw; c.Top = y; }
                else if (tg == "R") { c.Left = UI.D(32) + lw + gap; c.Width = w - lw - gap; c.Top = y; y += c.Height + UI.D(8); }
                else { c.Left = UI.D(32); c.Width = w; c.Top = y; y += c.Height + UI.D(8); }
            }
            pfHost.AutoScrollMinSize = new Size(0, y - y0 + UI.D(8));
        }

        void PfLoad()
        {
            ThreadPool.QueueUserWorkItem(delegate {
                PageFile.State st = PageFile.Read();
                try
                {
                    BeginInvoke((Action)delegate {
                        pfState = st;
                        pfMode = st.Mode;
                        pfDrive = 0;
                        string sys = Environment.GetEnvironmentVariable("SystemDrive");
                        for (int i = 0; i < st.Drives.Count; i++) if (string.Equals(st.Drives[i].Letter, sys, StringComparison.OrdinalIgnoreCase)) pfDrive = i;
                        foreach (string e in st.Entries)
                        {
                            long a, b;
                            string path = PageFile.Split(e, out a, out b)[0];
                            if (path.Length >= 2 && (a > 0 || b > 0))
                                for (int i = 0; i < st.Drives.Count; i++) if (string.Equals(st.Drives[i].Letter, path.Substring(0, 2), StringComparison.OrdinalIgnoreCase)) { pfDrive = i; break; }
                        }
                        PfFillFields();
                        PfRefreshUi();
                    });
                }
                catch { }
            });
        }

        void PfFillFields()
        {
            pfSync = true;
            pfInit.Text = ""; pfMax.Text = "";
            pfSync = false;
            if (pfState == null) return;
            int mx = (int)Math.Max(8192, pfState.RamMb * 4);
            pfSlInit.Max = mx; pfSlMax.Max = mx;
            pfSlInit.SetSilent(pfSlInit.Min); pfSlMax.SetSilent(pfSlMax.Min);
            if (pfDrive >= pfState.Drives.Count) return;
            string dl = pfState.Drives[pfDrive].Letter;
            foreach (string e in pfState.Entries)
            {
                long a, b;
                string path = PageFile.Split(e, out a, out b)[0];
                if (path.StartsWith(dl, StringComparison.OrdinalIgnoreCase) && (a > 0 || b > 0))
                {
                    pfInit.Text = a.ToString(); pfMax.Text = b.ToString();
                    return;
                }
            }
            PfRecommend();
        }

        void PfRecommend()
        {
            if (pfState == null || pfState.RamMb <= 0) return;
            long ini = pfState.RamMb * 3 / 2, max = pfState.RamMb * 3;
            if (max < 4096) max = 4096;
            if (ini > max) ini = max;
            pfInit.Text = ini.ToString();
            pfMax.Text = max.ToString();
        }

        void PfHints()
        {
            if (pfInitHint == null) return;
            long a = PfNum(pfInit), b = PfNum(pfMax);
            pfInitHint.Text = a > 0 ? string.Format(Loc.T("{0:N0} МБ ≈ {1:N1} ГБ"), a, a / 1024.0) : "";
            pfMaxHint.Text = b > 0 ? string.Format(Loc.T("{0:N0} МБ ≈ {1:N1} ГБ"), b, b / 1024.0) : "";
            PfPlaceParams();
        }

        void PfUpdateInfo()
        {
            if (pfState == null || pfGauge == null) return;
            long al = 0, cur = 0, peak = 0;
            foreach (PageFile.Use u in pfState.Usage) { al += u.Alloc; cur += u.Cur; peak += u.Peak; }
            int pct = al > 0 ? (int)Math.Min(100, Math.Round(cur * 100.0 / al)) : 0;
            bool changed = false;
            string center = pfState.Usage.Count > 0 ? pct + "%" : "—";
            if (pfGauge.Pct != pct || pfGauge.Center != center) { pfGauge.Pct = pct; pfGauge.Center = center; pfGauge.Invalidate(); changed = true; }
            string[] mn = { Loc.T("Авто (системный размер)"), Loc.T("Свой размер"), Loc.T("Отключён") };
            string[] lines = new string[4];
            lines[0] = string.Format(Loc.T("ОЗУ: {0:N1} ГБ"), pfState.RamMb / 1024.0);
            lines[1] = Loc.T("Режим:") + " " + mn[pfState.Mode];
            if (pfState.Usage.Count == 0) lines[2] = Loc.T("Файл подкачки сейчас не используется.");
            else
            {
                lines[2] = string.Format(Loc.T("Занято {0:N0} из {1:N0} МБ"), cur, al);
                lines[3] = string.Format(Loc.T("Пик: {0:N0} МБ"), peak);
            }
            for (int i = 0; i < pfInfo.Length; i++)
            {
                string tx = lines[i] ?? "";
                if (pfInfo[i].Text != tx) { pfInfo[i].Text = tx; changed = true; }
            }
            if (changed && pfHost != null) { pfHost.Dirty(); pfHost.Invalidate(true); }
        }

        void PfTick()
        {
            ThreadPool.QueueUserWorkItem(delegate {
                List<PageFile.Use> u = PageFile.ReadUsage();
                try
                {
                    BeginInvoke((Action)delegate {
                        if (pfState == null || pagePf == null || !pagePf.Visible) return;
                        pfState.Usage = u;
                        PfUpdateInfo();
                    });
                }
                catch { }
            });
        }

        void PfRefreshUi()
        {
            if (pfHost == null) return;
            for (int i = 0; i < 3; i++) { pfModeCards[i].On = (pfMode == i); pfModeCards[i].Invalidate(); }
            bool cust = pfMode == 1;
            Control[] cc = { pfInitHint, pfMaxHint, pfUnit1, pfUnit2, pfDiskLbl, pfFreeLbl, pfInitLbl, pfMaxLbl, pfSlInit, pfSlMax, pfInit, pfMax, pfRec };
            foreach (Control c in cc) c.Visible = cust;
            pfNote.Visible = !cust;
            pfNote.Text = pfMode == 0 ? "Параметры размера доступны только в режиме «Свой размер»." : "Параметры размера доступны только в режиме «Свой размер».";

            if (pfState != null)
            {
                for (int i = 0; i < pfDriveBtns.Length; i++)
                {
                    bool has = i < pfState.Drives.Count;
                    pfDriveBtns[i].Visible = cust && has;
                    if (has)
                    {
                        pfDriveBtns[i].Text = (pfDrive == i ? "✓  " : "") + pfState.Drives[i].Letter;
                        SetChipStyle(pfDriveBtns[i], pfDrive == i);
                    }
                }
                if (pfDrive < pfState.Drives.Count)
                    pfFreeLbl.Text = string.Format(Loc.T("Свободно {0:N0} ГБ · ОЗУ {1:N1} ГБ"), pfState.Drives[pfDrive].FreeMb / 1024.0, pfState.RamMb / 1024.0);

            }
            PfUpdateInfo();
            PfHints();
            PfPlaceParams();
            LayoutPf();
            pfHost.Dirty();
            pfHost.Invalidate(true);
        }

        long PfNum(TextBox t)
        {
            long v;
            return long.TryParse(t.Text.Trim(), out v) ? v : 0;
        }

        void PfApply()
        {
            if (pfState == null) return;
            List<string> ent = new List<string>();
            if (pfMode == 0) ent.Add(@"?:\pagefile.sys");
            else if (pfMode == 2)
            {
                if (LocMsg.Show("Без файла подкачки программы могут вылетать при нехватке памяти, а Windows не сохранит аварийный дамп. Всё равно отключить?", "Отключить файл подкачки", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            else
            {
                if (pfState.Drives.Count == 0 || pfDrive >= pfState.Drives.Count) { LocMsg.Show("Не найден подходящий диск."); return; }
                PageFile.Drv d = pfState.Drives[pfDrive];
                long ini = PfNum(pfInit), max = PfNum(pfMax);
                if (ini < 256) { LocMsg.Show("Начальный размер должен быть не меньше 256 МБ."); return; }
                if (max < ini) { LocMsg.Show("Максимальный размер не может быть меньше начального."); return; }
                long existing = 0;
                foreach (PageFile.Use u in pfState.Usage) if (u.Path.StartsWith(d.Letter, StringComparison.OrdinalIgnoreCase)) existing += u.Alloc;
                if (max > d.FreeMb + existing - 512) { LocMsg.Show("На выбранном диске недостаточно свободного места для такого размера."); return; }
                foreach (string e in pfState.Entries)
                {
                    long a, b;
                    string path = PageFile.Split(e, out a, out b)[0];
                    if (e.StartsWith("?:") || path.StartsWith(d.Letter, StringComparison.OrdinalIgnoreCase)) continue;
                    ent.Add(e);
                }
                ent.Add(d.Letter + @"\pagefile.sys " + ini + " " + max);
            }
            try
            {
                PageFile.Write(ent);
                AppendLog("Файл подкачки: настройки записаны");
                status.Text = Loc.T("Настройки файла подкачки сохранены. Нужна перезагрузка.");
                if (LocMsg.Show("Настройки сохранены. Они вступят в силу после перезагрузки. Перезагрузить компьютер сейчас?", "Файл подкачки", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    try { Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 10") { CreateNoWindow = true, UseShellExecute = false }); } catch { }
                }
                PfLoad();
            }
            catch (Exception ex)
            {
                LocMsg.Show("Не удалось сохранить настройки: " + ex.Message, "Файл подкачки", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        void LayoutScr()
        {
            if (scrHost == null || scrItems.Count == 0) return;
            int w = Math.Max(300, scrHost.ClientSize.Width - UI.D(64));
            int y0 = scrHost.AutoScrollPosition.Y;
            int y = y0 + UI.D(4);
            foreach (Control c in scrItems)
            {
                if (c is Label) { c.Left = UI.D(34); c.Top = y + UI.D(6); y += UI.D(30); }
                else { c.Left = UI.D(32); c.Width = w; c.Top = y; y += c.Height + UI.D(8); }
            }
            scrHost.AutoScrollMinSize = new Size(0, y - y0 + UI.D(8));
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (hotCapture)
            {
                Keys k = keyData & Keys.KeyCode;
                if (k == Keys.Escape) { EndHotCapture(); return true; }
                if ((k == Keys.Back || k == Keys.Delete) && hotTarget != 0)
                {
                    hotCapture = false;
                    ApplyHot(hotTarget, 0, 0);
                    return true;
                }
                if (k == Keys.ControlKey || k == Keys.ShiftKey || k == Keys.Menu || k == Keys.LWin || k == Keys.RWin) return true;
                int mod = 0;
                if ((keyData & Keys.Control) != 0) mod |= 2;
                if ((keyData & Keys.Alt) != 0) mod |= 1;
                if ((keyData & Keys.Shift) != 0) mod |= 4;
                bool fk = k >= Keys.F1 && k <= Keys.F12;
                if (mod == 0 && !fk)
                {
                    ShowToast(Loc.T("Горячая клавиша:"), Loc.T("Нужна клавиша Ctrl, Alt или Shift (либо F1–F12)."));
                    return true;
                }
                hotCapture = false;
                ApplyHot(hotTarget, mod, (int)k);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            try { UnregisterHotKey(Handle, HotId); UnregisterHotKey(Handle, ScrHotId); UnregisterHotKey(Handle, QuickHotId); } catch { }
            base.OnHandleDestroyed(e);
        }

        bool OverlayOn { get { return overlay != null && overlay.Visible; } }

        void UpdateOvBtn()
        {
            if (ovMainSw != null) SyncOvSwitches();
        }

        bool ovFpsFail;

        void ToggleOverlay()
        {
            if (OverlayOn)
            {
                ovTimer.Stop();
                if (ovFastTimer != null) ovFastTimer.Stop();
                overlay.Hide();
                ovFpsOk = false;
                FpsMon.Desired = false;
                ThreadPool.QueueUserWorkItem(delegate { FpsMon.Sync(); });
                UpdateOvBtn();
                AppendLog("Оверлей выключен.");
                return;
            }
            if (overlay == null) overlay = new OverlayForm();
            ApplyOvStyle();
            ovTick = 0;
            ovFpsFail = false;
            ovStats = null;
            NetMon.Reset();
            ovFps = -1;
            ovSw.Reset();
            OverlayTick(true);
            overlay.Show();
            if (ovTimer == null)
            {
                ovTimer = new System.Windows.Forms.Timer();
                ovTimer.Interval = 1000;
                ovTimer.Tick += delegate { OverlayTick(true); };
            }
            ovTimer.Start();
            if (ovFastTimer == null)
            {
                ovFastTimer = new System.Windows.Forms.Timer();
                ovFastTimer.Interval = 250;
                ovFastTimer.Tick += delegate { OvFastTick(); };
            }
            ovSmooth = -1;
            ovFastTimer.Start();
            UpdateOvBtn();
            AppendLog("Оверлей включён.");
        }

        static readonly float[] OvScales = { 0.85f, 1f, 1.25f };
        static readonly double[] OvOpacities = { 0.6, 0.88, 1.0 };

        void ApplyOvStyle()
        {
            if (overlay == null) return;
            overlay.ApplyStyle(OvScales[Settings.OvSize], OvOpacities[Settings.OvOp], Settings.OvBg);
        }

        void PlaceOverlay()
        {
            if (overlay == null) return;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int m = UI.D(16);
            int pos = Settings.OvPos;
            int x = (pos == 1 || pos == 3) ? wa.Right - overlay.Width - m : wa.Left + m;
            int y = (pos == 2 || pos == 3) ? wa.Bottom - overlay.Height - m : wa.Top + m;
            if (overlay.Left != x || overlay.Top != y) overlay.Location = new Point(x, y);
        }

        static bool OvOn(int i) { return Settings.OvMetrics[i] == '1'; }

        static string Lvl(int pct) { return pct >= 90 ? "2" : (pct >= 70 ? "1" : "0"); }

        FrameStats ovStats;
        volatile bool ovNetBusy;

        static string FpsTxt(double v) { return v < 0 ? "—" : Math.Round(v).ToString() + " FPS"; }

        double ovFps = -1;
        System.Windows.Forms.Timer ovRefTimer;

        void RequestOvRefresh()
        {
            if (!OverlayOn) return;
            if (ovRefTimer == null)
            {
                ovRefTimer = new System.Windows.Forms.Timer();
                ovRefTimer.Interval = 120;
                ovRefTimer.Tick += delegate { ovRefTimer.Stop(); if (OverlayOn) OverlayTick(false); };
            }
            ovRefTimer.Stop();
            ovRefTimer.Start();
        }

        double ovSmooth = -1;
        System.Windows.Forms.Timer ovFastTimer;

        double OvLive(double fallback)
        {
            uint p2;
            GetWindowThreadProcessId(GetForegroundWindow(), out p2);
            double r = FpsMon.RecentFps((int)p2);
            if (r < 0) { ovSmooth = -1; return fallback; }
            if (ovSmooth < 0 || Math.Abs(r - ovSmooth) > ovSmooth * 0.5) ovSmooth = r;
            else ovSmooth += (r - ovSmooth) * 0.5;
            return ovSmooth;
        }

        void OvFastTick()
        {
            if (!OverlayOn || !ovFpsOk || ovFps < 0 || !(OvOn(0) || OvOn(1))) return;
            double v = OvLive(ovFps);
            if (v < 0) return;
            bool same = OvOn(1) ? Math.Abs(v - ovFps) < 0.3 : Math.Round(v) == Math.Round(ovFps);
            if (same) return;
            ovFps = v;
            OverlayTick(false);
        }

        void OverlayTick(bool sample)
        {
            int cpu = SysMon.Cpu();
            double used, total;
            int pct;
            SysMon.Mem(out used, out total, out pct);

            bool wantFps = OvOn(0) || OvOn(1) || OvOn(10) || OvOn(11) || OvOn(12) || OvOn(13) || OvOn(15) || OvOn(16);
            if (wantFps && !ovFpsFail && !FpsMon.Desired)
            {
                FpsMon.Desired = true;
                ThreadPool.QueueUserWorkItem(delegate { FpsMon.Sync(); });
            }
            if (FpsMon.LastError.Length > 0)
            {
                ovFpsFail = true;
                AppendLog("Не удалось запустить сбор FPS: " + FpsMon.LastError);
                FpsMon.LastError = "";
                FpsMon.Desired = false;
            }
            bool nowOk = FpsMon.Desired && FpsMon.IsRunning;
            if (nowOk && !ovFpsOk) { ovSw.Reset(); ovSw.Start(); }
            ovFpsOk = nowOk;

            bool needCpu = OvOn(3) || OvOn(4), needRam = OvOn(6), needGpu = OvOn(7) || OvOn(8) || OvOn(9);
            if (sample && ovTick++ % 2 == 0 && !ovBusy && (needCpu || needRam || needGpu))
            {
                ovBusy = true;
                ThreadPool.QueueUserWorkItem(delegate {
                    SysMon.MonSlow res = null;
                    try { res = SysMon.Slow(needCpu, needRam, needGpu); } catch { }
                    try
                    {
                        BeginInvoke(new MethodInvoker(delegate {
                            if (res != null) ovSlow = res;
                            ovBusy = false;
                        }));
                    }
                    catch { ovBusy = false; }
                });
            }

            if (sample && OvOn(14) && !ovNetBusy)
            {
                ovNetBusy = true;
                ThreadPool.QueueUserWorkItem(delegate {
                    try { NetMon.Sample(); } catch { }
                    ovNetBusy = false;
                });
            }

            double fps = ovFps;
            if (sample)
            {
            fps = -1;
            if (ovFpsOk)
            {
                double secs = ovSw.Elapsed.TotalSeconds;
                ovSw.Reset();
                ovSw.Start();
                Dictionary<int, PidFrames> snap = FpsMon.Take();
                uint fpid;
                GetWindowThreadProcessId(GetForegroundWindow(), out fpid);
                PidFrames pf;
                if (secs > 0.3 && snap.TryGetValue((int)fpid, out pf) && pf.Count > 0)
                {
                    fps = pf.Count / secs;
                    if (ovStats == null || ovStats.Pid != (int)fpid) ovStats = new FrameStats((int)fpid);
                    ovStats.Add(pf.Ms, fps);
                }
            }
            if (fps >= 0) fps = OvLive(fps);
            ovFps = fps;
            }
            bool live = fps >= 0 && ovStats != null;

            SysMon.MonSlow s2 = ovSlow;
            List<string[]> rows = new List<string[]>();
            float[] graph = null;

            if (OvOn(0) || OvOn(1))
            {
                string fv = ovFpsFail ? "н/д" : "—";
                string fl = "0";
                if (ovFpsOk && fps >= 0)
                {
                    List<string> p = new List<string>();
                    if (OvOn(0)) p.Add(Math.Round(fps).ToString());
                    if (OvOn(1)) p.Add((1000.0 / fps).ToString("0.0") + " мс");
                    fv = string.Join("   ", p.ToArray());
                    fl = fps < 30 ? "2" : (fps < 45 ? "1" : "0");
                }
                rows.Add(new string[] { "FPS", Loc.T(fv), fl });
            }
            if (OvOn(10)) rows.Add(new string[] { "AVG", live ? FpsTxt(ovStats.Avg()) : (ovFpsFail ? Loc.T("н/д") : "—"), "0" });
            if (OvOn(11)) rows.Add(new string[] { "MIN", live ? FpsTxt(ovStats.Min()) : (ovFpsFail ? Loc.T("н/д") : "—"), "0" });
            if (OvOn(12)) rows.Add(new string[] { "1% LOW", live ? FpsTxt(ovStats.Low1()) : (ovFpsFail ? Loc.T("н/д") : "—"), "0" });
            if (OvOn(16))
            {
                string sv = ovFpsFail ? Loc.T("н/д") : "—";
                string sl = "0";
                if (live)
                {
                    int sc = ovStats.Stutters60();
                    sv = sc.ToString() + Loc.T(" за мин") + "   " + Loc.T("макс ") + Math.Round(ovStats.Max60()).ToString() + Loc.T(" мс");
                    sl = sc >= 10 ? "2" : (sc >= 3 ? "1" : "0");
                }
                rows.Add(new string[] { "STUT", sv, sl });
            }
            if (OvOn(13)) graph = (live) ? ovStats.Graph() : new float[0];
            float[] ftAvg = null, ftMax = null;
            if (OvOn(15))
            {
                ftAvg = live ? ovStats.GraphAvg() : new float[0];
                ftMax = live ? ovStats.GraphMax() : new float[0];
            }

            if (OvOn(2) || OvOn(3) || OvOn(4))
            {
                List<string> p = new List<string>();
                if (OvOn(2)) p.Add(cpu.ToString() + " %");
                if (OvOn(3) && s2 != null && s2.CpuMhz > 0) p.Add((s2.CpuMhz / 1000.0).ToString("0.00") + " ГГц");
                if (OvOn(4) && s2 != null && s2.CpuTemp > -999) p.Add(s2.CpuTemp.ToString("0") + " °C");
                rows.Add(new string[] { "CPU", Loc.T(p.Count > 0 ? string.Join("   ", p.ToArray()) : "…"), OvOn(2) ? Lvl(cpu) : "0" });
            }

            if (OvOn(5) || OvOn(6))
            {
                List<string> p = new List<string>();
                if (OvOn(5)) p.Add(used.ToString("0.0") + "/" + total.ToString("0.0") + " ГБ (" + pct.ToString() + " %)");
                if (OvOn(6) && s2 != null && s2.RamMhz > 0) p.Add(s2.RamMhz.ToString("0") + " МГц");
                rows.Add(new string[] { "RAM", Loc.T(p.Count > 0 ? string.Join("   ", p.ToArray()) : "…"), OvOn(5) ? Lvl(pct) : "0" });
            }

            if (OvOn(7) || OvOn(8) || OvOn(9))
            {
                List<string> p = new List<string>();
                string lv2 = "0";
                if (s2 != null)
                {
                    if (OvOn(7) && s2.GpuLoad >= 0) { p.Add(s2.GpuLoad.ToString() + " %"); lv2 = Lvl(s2.GpuLoad); }
                    if (OvOn(8) && s2.VramUsedMb >= 0)
                    {
                        string vm = "VRAM " + (s2.VramUsedMb / 1024.0).ToString("0.0");
                        if (s2.VramTotalMb > 0) vm += "/" + (s2.VramTotalMb / 1024.0).ToString("0.0");
                        p.Add(vm + " ГБ");
                    }
                    if (OvOn(9) && s2.GpuTemp > -999) p.Add(s2.GpuTemp.ToString("0") + " °C");
                }
                rows.Add(new string[] { "GPU", Loc.T(p.Count > 0 ? string.Join("   ", p.ToArray()) : "…"), lv2 });
            }

            if (OvOn(14))
                rows.Add(new string[] { "NET", Loc.T("↓ " + NetMon.Fmt(NetMon.Down) + "   ↑ " + NetMon.Fmt(NetMon.Up)), "0" });

            if (rows.Count == 0 && graph == null && ftMax == null) rows.Add(new string[] { "—", Loc.T("Нет выбранных показателей"), "0" });
            overlay.SetRows(rows, graph, ftAvg, ftMax);
            PlaceOverlay();
        }

        Panel pageOv;
        ScrollHost ovHost;
        NavItem navOv;
        List<Control> ovItems = new List<Control>();
        ToggleSwitch ovMainSw;
        ToggleSwitch[] ovSwitches = new ToggleSwitch[17];
        bool ovSuppress;
        GradButton[][] ovChips = new GradButton[4][];
        Label[] ovChipLabels = new Label[4];
        GradientPanel ovApCard;

        static readonly string[][] OvDefs = {
            new string[] { "FPS", "Кадров в секунду в активной игре" },
            new string[] { "Время кадра", "Сколько миллисекунд занимает один кадр" },
            new string[] { "Загрузка процессора", "Процент загрузки ЦП" },
            new string[] { "Частота процессора", "Текущая частота в ГГц" },
            new string[] { "Температура процессора", "Если Windows её отдаёт" },
            new string[] { "Оперативная память", "Занято из общего объёма" },
            new string[] { "Частота памяти", "Рабочая частота модулей ОЗУ" },
            new string[] { "Загрузка видеокарты", "Только для NVIDIA" },
            new string[] { "Видеопамять", "Занято из общего объёма" },
            new string[] { "Температура видеокарты", "Только для NVIDIA" },
            new string[] { "Средний FPS", "Среднее за последние минуты игры" },
            new string[] { "Минимальный FPS", "Самое низкое значение за секунду" },
            new string[] { "1% Low", "Частота самых медленных 1% кадров" },
            new string[] { "График FPS", "Динамика частоты кадров за минуту" },
            new string[] { "Скорость сети", "Скорость загрузки и отдачи" },
            new string[] { "График времени кадра", "Столбцы показывают худший кадр секунды, линия — средний" },
            new string[] { "Статтеры", "Число рывков за минуту и самый долгий кадр" }
        };
        static readonly int[] OvOrder = { 0, 1, 10, 11, 12, 13, 15, 16, 2, 3, 4, 5, 6, 7, 8, 9, 14 };

        static readonly string[][] OvChipNames = {
            new string[] { "Слева сверху", "Справа сверху", "Слева снизу", "Справа снизу" },
            new string[] { "Мелкий", "Средний", "Крупный" },
            new string[] { "Прозрачный", "Обычный", "Плотный" },
            new string[] { "С фоном", "Без фона" }
        };
        static readonly string[] OvChipTitles = { "Положение", "Размер", "Прозрачность", "Фон оверлея" };

        GradientPanel OvCard(int h)
        {
            GradientPanel c = new GradientPanel();
            c.C1 = CCard1; c.C2 = CCard2; c.Angle = 0f;
            c.Height = h;
            c.Paint += delegate(object o, PaintEventArgs e) {
                using (Pen pen = new Pen(CLine))
                    e.Graphics.DrawRectangle(pen, 0, 0, c.Width - 1, c.Height - 1);
            };
            return c;
        }

        GradientPanel OvSwitchCard(string title, string desc, out ToggleSwitch sw)
        {
            GradientPanel card = OvCard(UI.D(62));
            Label tl = MakeLabel(title, 11.5f, FontStyle.Bold, CStrong);
            tl.Left = UI.D(22); tl.Top = UI.D(9);
            Label dl = MakeLabel(desc, 9.5f, FontStyle.Regular, CMuted);
            dl.Left = UI.D(23); dl.Top = UI.D(32);
            ToggleSwitch s2 = new ToggleSwitch();
            card.Controls.Add(tl);
            card.Controls.Add(dl);
            card.Controls.Add(s2);
            card.Resize += delegate {
                s2.Left = card.Width - UI.D(28) - s2.Width;
                s2.Top = (card.Height - s2.Height) / 2;
            };
            sw = s2;
            return card;
        }

        GradientPanel OvTile(string title, string desc, out ToggleSwitch sw)
        {
            GradientPanel card = OvCard(UI.D(46));
            card.Tag = "T";
            Label tl = MakeLabel(title, 10.5f, FontStyle.Bold, CStrong);
            tl.Left = UI.D(16); tl.Top = UI.D(12);
            InfoIcon ii = new InfoIcon(desc);
            ii.Top = UI.D(12);
            ToggleSwitch s2 = new ToggleSwitch();
            s2.Width = UI.D(46); s2.Height = UI.D(24);
            card.Controls.Add(tl);
            card.Controls.Add(ii);
            card.Controls.Add(s2);
            card.Resize += delegate {
                s2.Left = card.Width - UI.D(16) - s2.Width;
                s2.Top = (card.Height - s2.Height) / 2;
            };
            sw = s2;
            return card;
        }

        Label OvHeading(string text)
        {
            Label l = MakeLabel(text, 10f, FontStyle.Bold, CMuted);
            return l;
        }

        System.Windows.Forms.Timer saveTimer;

        void SaveLater()
        {
            if (saveTimer == null)
            {
                saveTimer = new System.Windows.Forms.Timer();
                saveTimer.Interval = 600;
                saveTimer.Tick += delegate { saveTimer.Stop(); Settings.Save(); };
            }
            saveTimer.Stop();
            saveTimer.Start();
        }

        void SetOvMetric(int i, bool on)
        {
            char[] a = Settings.OvMetrics.ToCharArray();
            a[i] = on ? '1' : '0';
            Settings.OvMetrics = new string(a);
            SaveLater();
            if (i <= 1 && on) ovFpsFail = false;
        }

        void SetChipStyle(GradButton b, bool on)
        {
            if (on) { b.C1 = Theme.C(12); b.C2 = Theme.C(13); b.ForeColor = Theme.C(14); b.Outline = Color.Empty; }
            else { b.C1 = Theme.C(15); b.C2 = Theme.C(16); b.ForeColor = CText; b.Outline = Theme.C(17); }
            b.Invalidate();
        }

        int OvSel(int group) { return group == 0 ? Settings.OvPos : (group == 1 ? Settings.OvSize : (group == 2 ? Settings.OvOp : (Settings.OvBg ? 0 : 1))); }

        void RefreshOvChips()
        {
            for (int g = 0; g < ovChips.Length; g++)
                for (int i = 0; i < ovChips[g].Length; i++)
                {
                    bool on = OvSel(g) == i;
                    ovChips[g][i].Text = (on ? "✓  " : "") + OvChipNames[g][i];
                    SetChipStyle(ovChips[g][i], on);
                }
        }

        void OvChipClick(int group, int idx)
        {
            if (group == 0) Settings.OvPos = idx;
            else if (group == 1) Settings.OvSize = idx;
            else if (group == 2) Settings.OvOp = idx;
            else Settings.OvBg = idx == 0;
            SaveLater();
            RefreshOvChips();
            LayoutOvChips();
            ApplyOvStyle();
            RequestOvRefresh();
        }

        void SyncOvSwitches()
        {
            ovSuppress = true;
            for (int i = 0; i < ovSwitches.Length; i++) if (ovSwitches[i] != null) ovSwitches[i].Checked = OvOn(i);
            if (ovMainSw != null) ovMainSw.Checked = OverlayOn;
            ovSuppress = false;
        }

        void SetAllOv(bool all)
        {
            Settings.OvMetrics = all ? new string('1', 17) : "1" + new string('0', 16);
            ovFpsFail = false;
            SyncOvSwitches();
            SaveLater();
            RequestOvRefresh();
        }

        void BuildOvPage()
        {
            pageOv = new Panel();
            pageOv.Dock = DockStyle.Fill;
            pageOv.BackColor = Color.Transparent;
            content.Controls.Add(pageOv);

            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = UI.D(92);
            header.BackColor = Color.Transparent;
            Label t = MakeLabel("Оверлей", 20f, FontStyle.Bold, CStrong);
            t.Left = UI.D(32); t.Top = UI.D(14);
            Label sub = MakeLabel("Выберите, что показывать поверх игры. Включение и выключение — по горячей клавише.", 10.5f, FontStyle.Regular, CMuted);
            sub.Left = UI.D(34); sub.Top = UI.D(54);
            header.Controls.Add(t);
            header.Controls.Add(sub);
            pageOv.Controls.Add(header);

            ovHost = new ScrollHost();
            ovHost.UseSnapshot = true;
            ovHost.Dock = DockStyle.Fill;
            ovHost.BackColor = Color.Transparent;
            pageOv.Controls.Add(ovHost);
            ovHost.BringToFront();
            ovHost.Resize += delegate { LayoutOv(); };

            ToggleSwitch ms;
            GradientPanel main = OvSwitchCard("Показывать оверлей", "Сочетание клавиш можно изменить ниже", out ms);
            ovMainSw = ms;
            ms.CheckedChanged += delegate {
                if (ovSuppress) return;
                if (ms.Checked != OverlayOn) ToggleOverlay();
            };


            Panel btnRow = new Panel();
            btnRow.Height = UI.D(44);
            btnRow.BackColor = Color.Transparent;
            GradButton bAll = MakeBtn("Включить всё", 0);
            bAll.Width = UI.D(190);
            bAll.Left = 0; bAll.Top = UI.D(2);
            GradButton bFps = MakeBtn("Отключить всё, кроме FPS", 0);
            bFps.Width = UI.D(300);
            bFps.Left = UI.D(200); bFps.Top = UI.D(2);
            bAll.Click += delegate { SetAllOv(true); };
            bFps.Click += delegate { SetAllOv(false); };
            btnRow.Controls.Add(bAll);
            btnRow.Controls.Add(bFps);
            string[] ovGrpNames = { "FPS И КАДРЫ", "ПРОЦЕССОР", "ОПЕРАТИВНАЯ ПАМЯТЬ", "ВИДЕОКАРТА", "СЕТЬ" };
            int[][] ovGrps = {
                new int[] { 0, 1, 10, 11, 12, 13, 15, 16 },
                new int[] { 2, 3, 4 },
                new int[] { 5, 6 },
                new int[] { 7, 8, 9 },
                new int[] { 14 }
            };
            for (int gi = 0; gi < ovGrps.Length; gi++)
            {
                ovItems.Add(OvHeading(ovGrpNames[gi]));
                for (int k = 0; k < ovGrps[gi].Length; k++)
                {
                    int idx = ovGrps[gi][k];
                    ToggleSwitch sw;
                    GradientPanel c = OvTile(OvDefs[idx][0], OvDefs[idx][1], out sw);
                    sw.Checked = OvOn(idx);
                    sw.CheckedChanged += delegate {
                        if (ovSuppress) return;
                        SetOvMetric(idx, sw.Checked);
                        RequestOvRefresh();
                    };
                    ovSwitches[idx] = sw;
                    ovItems.Add(c);
                }
            }

            Label apHead = OvHeading("ВНЕШНИЙ ВИД");
            ovApCard = OvCard(UI.D(242));
            for (int g = 0; g < 4; g++)
            {
                int grp = g;
                Label gl = MakeLabel(OvChipTitles[g], 10.5f, FontStyle.Bold, CText);
                gl.Left = UI.D(22);
                ovApCard.Controls.Add(gl);
                ovChipLabels[g] = gl;
                ovChips[g] = new GradButton[OvChipNames[g].Length];
                for (int i = 0; i < ovChips[g].Length; i++)
                {
                    int ci = i;
                    GradButton ch = new GradButton();
                ch.Pill = true;
                    ch.Height = UI.D(32);
                    ch.Font = UI.F(9f, FontStyle.Bold);
                    ch.Click += delegate { OvChipClick(grp, ci); };
                    ovChips[g][i] = ch;
                    ovApCard.Controls.Add(ch);
                }
            }
            RefreshOvChips();

            ovItems.Insert(0, ovApCard);
            ovItems.Insert(0, apHead);
            ovItems.Insert(0, main);
            ovItems.Insert(1, btnRow);

            Panel hotRow = new Panel();
            hotRow.Height = UI.D(44);
            hotRow.BackColor = Color.Transparent;
            Label hl = MakeLabel("Горячая клавиша:", 10.5f, FontStyle.Bold, CText);
            hl.Left = UI.D(4); hl.Top = UI.D(11);
            bHot = MakeBtn("", 0);
            bHot.Width = UI.D(260);
            bHot.Left = UI.D(200); bHot.Top = UI.D(2);
            bHot.Click += delegate { hotTarget = 0; hotCapture = true; RefreshHotBtn(); };
            bHot.LostFocus += delegate { if (hotCapture) EndHotCapture(); };
            GradButton bHotReset = MakeBtn("Сбросить", 0);
            bHotReset.Width = UI.D(150);
            bHotReset.Left = UI.D(470); bHotReset.Top = UI.D(2);
            bHotReset.Click += delegate { hotCapture = false; ApplyHotkey(6, 0x4F); };
            hotRow.Controls.Add(hl);
            hotRow.Controls.Add(bHot);
            hotRow.Controls.Add(bHotReset);
            RefreshHotBtn();
            ovItems.Insert(1, hotRow);

            foreach (Control c in ovItems) ovHost.Controls.Add(c);
            Loc.Changed += LayoutOv;
            LayoutOv();
            pageOv.Visible = false;
        }

        void LayoutOvChips()
        {
            if (ovChips[0] != null && ovChips[0][0] != null)
            {
                for (int g = 0; g < 4; g++)
                {
                    int ry = UI.D(16) + g * UI.D(56);
                    ovChipLabels[g].Top = ry + UI.D(6);
                    int x = UI.D(150);
                    int bw = 0;
                    for (int i = 0; i < ovChips[g].Length; i++)
                        bw = Math.Max(bw, TextRenderer.MeasureText("✓  " + Loc.T(OvChipNames[g][i]), ovChips[g][i].Font).Width + UI.D(34));
                    for (int i = 0; i < ovChips[g].Length; i++)
                    {
                        GradButton b = ovChips[g][i];
                        b.Left = x; b.Top = ry; b.Width = bw;
                        x += bw + UI.D(8);
                    }
                }
            }
        }

        void LayoutOv()
        {
            if (ovHost == null || ovItems.Count == 0) return;
            int w = Math.Max(300, ovHost.ClientSize.Width - UI.D(64));
            int y0 = ovHost.AutoScrollPosition.Y;
            int y = y0 + UI.D(4);
            int gap = UI.D(8), cw = (w - gap) / 2, col = 0, rowH = 0;
            foreach (Control c in ovItems)
            {
                bool tile = (c.Tag as string) == "T";
                if (!tile && col != 0) { y += rowH + UI.D(6); col = 0; rowH = 0; }
                if (tile)
                {
                    c.Left = UI.D(32) + col * (cw + gap); c.Width = cw; c.Top = y;
                    Label tl = c.Controls[0] as Label;
                    if (tl != null && c.Controls.Count > 1) c.Controls[1].Left = tl.Left + tl.PreferredWidth + UI.D(8);
                    rowH = c.Height;
                    if (col == 0) col = 1;
                    else { y += c.Height + UI.D(6); col = 0; rowH = 0; }
                }
                else if (c is Label) { c.Left = UI.D(34); c.Top = y + UI.D(6); y += UI.D(30); }
                else if (c is GradButton) { c.Left = UI.D(32); c.Top = y; y += c.Height + UI.D(8); }
                else { c.Left = UI.D(32); c.Width = w; c.Top = y; y += c.Height + UI.D(8); }
            }
            if (col != 0) y += rowH + UI.D(6);
            LayoutOvChips();
            ovHost.AutoScrollMinSize = new Size(0, y - y0 + UI.D(8));
        }

        GradientPanel MakeCard(string title, string desc)
        {
            GradientPanel c = new GradientPanel();
            c.C1 = CCard1; c.C2 = CCard2; c.Angle = 0f;
            c.Height = UI.D(124);
            c.Paint += delegate(object o, PaintEventArgs e) {
                using (Pen pen = new Pen(CLine))
                    e.Graphics.DrawRectangle(pen, 0, 0, c.Width - 1, c.Height - 1);
            };
            Label tl = MakeLabel(title, 14f, FontStyle.Bold, CStrong);
            tl.Left = UI.D(22); tl.Top = UI.D(14);
            Label dl = MakeLabel(desc, 10f, FontStyle.Regular, CMuted);
            dl.Left = UI.D(24); dl.Top = UI.D(46);
            c.Controls.Add(tl);
            c.Controls.Add(dl);
            return c;
        }

        void BuildNetPage()
        {
            pageNet = new Panel();
            pageNet.Dock = DockStyle.Fill;
            pageNet.BackColor = Color.Transparent;
            content.Controls.Add(pageNet);

            Label title = MakeLabel("YouTube, Discord, Telegram", 20f, FontStyle.Bold, CStrong);
            title.Left = UI.D(32); title.Top = UI.D(14);
            Label sub = MakeLabel("Запуск и управление уже установленными zapret и TG WS Proxy.", 10.5f, FontStyle.Regular, CMuted);
            sub.Left = UI.D(34); sub.Top = UI.D(54);
            pageNet.Controls.Add(title);
            pageNet.Controls.Add(sub);

            cardZap = MakeCard("Zapret для YouTube и Discord", "Проект zapret-discord-youtube (Flowseal). Папка установки: C:\\zapret");
            cardZap.Top = UI.D(88);
            GradButton z2 = MakeBtn("Запустить", 1);
            z2.Left = UI.D(22); z2.Top = UI.D(76); z2.Width = UI.D(270);
            z2.Click += delegate { RunJob("zapret: открыть service.bat", delegate(ProgressCb cb) { return Net.OpenZapret(cb); }); };
            cardZap.Controls.Add(z2);
            pageNet.Controls.Add(cardZap);

            cardTg = MakeCard("TG WS Proxy для Telegram", "Локальный MTProto-прокси (Flowseal). Папка установки: C:\\TgWsProxy");
            cardTg.Top = UI.D(226);
            GradButton t2 = MakeBtn("Запустить", 1);
            t2.Left = UI.D(22); t2.Top = UI.D(76); t2.Width = UI.D(270);
            t2.Click += delegate { RunJob("TG WS Proxy: запуск", delegate(ProgressCb cb) { return Net.RunTg(cb); }); };
            cardTg.Controls.Add(t2);
            pageNet.Controls.Add(cardTg);

            GradButton repos = MakeBtn("Открыть страницы проектов на GitHub", 0);
            repos.Left = UI.D(32); repos.Top = UI.D(364); repos.Width = UI.D(350);
            repos.Click += delegate {
                try
                {
                    Process.Start("https://github.com/Flowseal/zapret-discord-youtube");
                    Process.Start("https://github.com/Flowseal/tg-ws-proxy");
                    AppendLog("Открыты страницы проектов на GitHub.");
                }
                catch { }
            };
            pageNet.Controls.Add(repos);

            pageNet.Resize += delegate {
                int w = Math.Max(300, pageNet.Width - UI.D(64));
                cardZap.Left = UI.D(32); cardZap.Width = w;
                cardTg.Left = UI.D(32); cardTg.Width = w;
            };
            cardZap.Left = UI.D(32); cardZap.Width = UI.D(760);
            cardTg.Left = UI.D(32); cardTg.Width = UI.D(760);
        }

        void BuildCfgPage()
        {
            pageCfg = new Panel();
            pageCfg.Dock = DockStyle.Fill;
            pageCfg.BackColor = Color.Transparent;
            content.Controls.Add(pageCfg);

            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = UI.D(92);
            header.BackColor = Color.Transparent;
            Label t = MakeLabel("PC Config", 20f, FontStyle.Bold, CStrong);
            t.Left = UI.D(32); t.Top = UI.D(14);
            Label sub = MakeLabel("Краткая сводка о комплектующих вашего компьютера.", 10.5f, FontStyle.Regular, CMuted);
            sub.Left = UI.D(34); sub.Top = UI.D(54);
            btnCfgRefresh = MakeBtn("Обновить", 0);
            btnCfgRefresh.Width = UI.D(140);
            btnCfgRefresh.Top = UI.D(44);
            btnCfgRefresh.Click += delegate { LoadCfg(true); };
            header.Controls.Add(t);
            header.Controls.Add(sub);
            header.Controls.Add(btnCfgRefresh);
            GradButton btnCfgSys = MakeBtn("О системе", 1);
            btnCfgSys.Width = UI.D(140);
            btnCfgSys.Top = UI.D(44);
            btnCfgSys.Click += delegate { ShowSysInfo(); };
            header.Controls.Add(btnCfgSys);
            header.Resize += delegate {
                btnCfgRefresh.Left = header.ClientSize.Width - UI.D(32) - btnCfgRefresh.Width;
                btnCfgSys.Left = btnCfgRefresh.Left - UI.D(12) - btnCfgSys.Width;
            };
            pageCfg.Controls.Add(header);

            cfgHost = new ScrollHost();
            cfgHost.Dock = DockStyle.Fill;
            cfgHost.BackColor = Color.Transparent;
            cfgHost.Resize += delegate { LayoutCfg(); };
            pageCfg.Controls.Add(cfgHost);
            cfgHost.BringToFront();

            cfgDiag = new PcDiagram();
            cfgDiag.SizeNeeded += delegate { LayoutCfg(); };
            cfgHost.Controls.Add(cfgDiag);
            cfgState = MakePill(Joke());
            cfgState.Left = UI.D(32); cfgState.Top = UI.D(6);
            cfgHost.Controls.Add(cfgState);
            pageCfg.Visible = false;
        }

        GradientPanel MakeInfoCard(string title, List<string> lines, List<string> urls)
        {
            GradientPanel c = new GradientPanel();
            c.C1 = CCard1; c.C2 = CCard2; c.Angle = 0f;
            c.Height = UI.D(16 + 26 + 26 * lines.Count + 4);
            c.Paint += delegate(object o, PaintEventArgs e) {
                using (Pen pen = new Pen(CLine))
                    e.Graphics.DrawRectangle(pen, 0, 0, c.Width - 1, c.Height - 1);
            };
            Label tl = MakeLabel(title.ToUpper(), 9.5f, FontStyle.Bold, CAccent);
            tl.Left = UI.D(22); tl.Top = UI.D(12);
            c.Controls.Add(tl);
            int y = UI.D(38);
            int idx = 0;
            foreach (string line in lines)
            {
                Label l = MakeLabel(line, 12f, FontStyle.Regular, CStrong);
                l.Left = UI.D(22); l.Top = y;
                c.Controls.Add(l);
                string url = (urls != null && idx < urls.Count) ? urls[idx] : null;
                if (!string.IsNullOrEmpty(url))
                {
                    string target = url;
                    Label lk = MakeLabel("Ссылка на драйвер", 10.5f, FontStyle.Regular, CAccent);
                    lk.Cursor = Cursors.Hand;
                    lk.Top = y + UI.D(1);
                    lk.MouseEnter += delegate { lk.Font = new Font(lk.Font, FontStyle.Underline); };
                    lk.MouseLeave += delegate { lk.Font = new Font(lk.Font, FontStyle.Regular); };
                    lk.Click += delegate {
                        try { Process.Start(target); }
                        catch (Exception ex) { status.Text = "Не удалось открыть ссылку: " + ex.Message; }
                    };
                    c.Controls.Add(lk);
                    c.Resize += delegate { lk.Left = c.Width - UI.D(22) - lk.Width; };
                }
                idx++;
                y += UI.D(26);
            }
            return c;
        }

        void LayoutCfg()
        {
            if (cfgHost == null) return;
            int w = Math.Max(300, cfgHost.ClientSize.Width - UI.D(64));
            int y0 = cfgHost.AutoScrollPosition.Y;
            int y = y0;
            if (cfgDiag != null)
            {
                if (cfgState != null && cfgState.Visible) y += UI.D(44);
                cfgDiag.Left = UI.D(32); cfgDiag.Width = w; cfgDiag.Top = y;
                y += cfgDiag.Height + UI.D(10);
            }
            foreach (GradientPanel c in cfgCards)
            {
                c.Left = UI.D(32); c.Width = w; c.Top = y;
                y += c.Height + UI.D(10);
            }
            cfgHost.AutoScrollMinSize = new Size(0, y - y0 + UI.D(8));
        }

        void LoadCfg(bool force)
        {
            if (cfgLoading || (cfgLoaded && !force)) return;
            cfgLoading = true;
            btnCfgRefresh.Enabled = false;
            cfgState.Text = Joke();
            cfgState.Visible = true;
            BackgroundWorker bw = new BackgroundWorker();
            bw.DoWork += delegate(object s, DoWorkEventArgs e) {
                try { e.Result = HwInfo.Collect(); }
                catch (Exception ex) { e.Result = ex.Message; }
            };
            bw.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs e) {
                cfgLoading = false;
                if (!busy) btnCfgRefresh.Enabled = true;
                foreach (GradientPanel c in cfgCards) { cfgHost.Controls.Remove(c); c.Dispose(); }
                cfgCards.Clear();
                List<HwInfo.Item> items = e.Result as List<HwInfo.Item>;
                if (e.Error != null || items == null)
                {
                    cfgState.Text = "Не удалось получить данные о комплектующих.";
                    return;
                }
                cfgState.Visible = false;
                if (cfgDiag != null) cfgDiag.SetData(items);
                cfgLoaded = true;
                cfgHost.AutoScrollPosition = new Point(0, 0);
                LayoutCfg();
                AppendLog("PC Config: данные о комплектующих обновлены.");
            };
            bw.RunWorkerAsync();
        }

        void ShowSysInfo()
        {
            Form f = new Form();
            f.Text = Loc.T("О системе");
            f.FormBorderStyle = FormBorderStyle.FixedDialog;
            f.MaximizeBox = false; f.MinimizeBox = false;
            f.ShowInTaskbar = false;
            f.StartPosition = FormStartPosition.CenterParent;
            f.BackColor = CBg1;
            f.ClientSize = new Size(UI.D(640), UI.D(440));
            f.Font = UI.F(10f, FontStyle.Regular);

            string[] titles = new string[] { "Выпуск Windows", "Версия", "Лицензия активирована", "Тип системы", "Имя устройства" };
            Label[] vals = new Label[5];
            int y = UI.D(24);
            for (int i = 0; i < 5; i++)
            {
                Label tl = MakeLabel(titles[i].ToUpper(), 9f, FontStyle.Bold, CAccent);
                tl.Left = UI.D(28); tl.Top = y;
                f.Controls.Add(tl);
                vals[i] = MakeLabel("Считываю...", 12f, FontStyle.Regular, CStrong);
                vals[i].Left = UI.D(28); vals[i].Top = y + UI.D(22);
                f.Controls.Add(vals[i]);
                y += UI.D(62);
            }

            TextBox tb = new TextBox();
            tb.Font = UI.F(11f, FontStyle.Regular);
            tb.BackColor = Theme.C(15); tb.ForeColor = CStrong;
            tb.BorderStyle = BorderStyle.FixedSingle;
            tb.MaxLength = 15;
            tb.Left = UI.D(28); tb.Top = y - UI.D(62) + UI.D(22);
            tb.Width = UI.D(280);
            tb.Visible = false;
            f.Controls.Add(tb);

            GradButton bRen = MakeBtn("Переименовать", 1);
            bRen.Width = UI.D(180);
            bRen.Left = tb.Left + tb.Width + UI.D(12);
            bRen.Top = tb.Top - UI.D(6);
            bRen.Enabled = false;
            f.Controls.Add(bRen);

            Label hint = MakeLabel("Новое имя вступит в силу после перезагрузки компьютера.", 9.5f, FontStyle.Regular, CMuted);
            hint.Left = UI.D(28); hint.Top = y + UI.D(8) - UI.D(24) + UI.D(40);
            f.Controls.Add(hint);

            bRen.Click += delegate {
                string name = tb.Text.Trim();
                string err = SysInfo.Validate(name);
                if (err != null) { LocMsg.Show(f, err, "Имя устройства", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                if (string.Equals(name, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return;
                if (LocMsg.Show(f, "Изменить имя устройства на «" + name + "»?", "Имя устройства", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                try
                {
                    SysInfo.Rename(name);
                    AppendLog("Имя устройства изменено на " + name + ". Требуется перезагрузка.");
                    LocMsg.Show(f, "Имя изменено. Перезагрузите компьютер, чтобы оно вступило в силу.", "Имя устройства", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    LocMsg.Show(f, "Не удалось изменить имя: " + ex.Message, "Имя устройства", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };

            BackgroundWorker bw = new BackgroundWorker();
            bw.DoWork += delegate(object o, DoWorkEventArgs e) { e.Result = SysInfo.Collect(); };
            bw.RunWorkerCompleted += delegate(object o, RunWorkerCompletedEventArgs e) {
                if (f.IsDisposed) return;
                string[] r = e.Result as string[];
                if (e.Error != null || r == null)
                {
                    for (int i = 0; i < 4; i++) vals[i].Text = "Не удалось определить";
                    return;
                }
                for (int i = 0; i < 4; i++) vals[i].Text = r[i];
                vals[2].ForeColor = r[2].StartsWith("Да") ? Theme.C(32) : Theme.C(30);
                vals[4].Visible = false;
                tb.Text = r[4]; tb.Visible = true; bRen.Enabled = true;
            };
            bw.RunWorkerAsync();
            f.ShowDialog(this);
            f.Dispose();
        }

        void BuildWelPage()
        {
            pageWel = new Panel();
            pageWel.Dock = DockStyle.Fill;
            pageWel.BackColor = Color.Transparent;
            content.Controls.Add(pageWel);

            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = UI.D(92);
            header.BackColor = Color.Transparent;
            Label t = MakeLabel("Добро пожаловать в PC Boost", 20f, FontStyle.Bold, CStrong);
            t.Left = UI.D(32); t.Top = UI.D(14);
            Label sub = MakeLabel("Очистка, оптимизация, мониторинг, оверлей и скриншоты в одном приложении.", 10.5f, FontStyle.Regular, CMuted);
            sub.Left = UI.D(34); sub.Top = UI.D(54);
            header.Controls.Add(t);
            header.Controls.Add(sub);
            pageWel.Controls.Add(header);

            welHost = new ScrollHost();
            welHost.Dock = DockStyle.Fill;
            welHost.BackColor = Color.Transparent;
            welHost.Resize += delegate { LayoutWel(); };
            pageWel.Controls.Add(welHost);
            welHost.BringToFront();

            AddWelCard("ДЛЯ ЧЕГО НУЖНА ПРОГРАММА",
                "PC Boost собирает в одном окне то, что обычно приходится искать в настройках",
                "Windows и сторонних утилитах: очистку, оптимизацию, мониторинг, оверлей и скриншоты.",
                "Всё работает локально на вашем компьютере, без регистрации и учётных записей.");
            AddWelCard("ЧТО ВНУТРИ",
                "Очистка Windows и Оптимизация: освободят место и ускорят систему.",
                "Автозагрузка и Настройка проводника: уберут лишнее и настроят Windows под вас.",
                "PC Config: характеристики ПК и ссылки на драйверы для ваших комплектующих.",
                "Мониторинг: загрузка и температуры в реальном времени, с фильтрами.",
                "YouTube, Discord, Telegram: запуск zapret и TG WS Proxy.");
            AddWelCard("ОВЕРЛЕЙ ПОВЕРХ ИГР",
                "Показывает FPS, время кадра, загрузку и температуры прямо поверх игры.",
                "Выбирайте до 17 показателей, положение, размер, прозрачность и фон.",
                "Включение и выключение по горячей клавише, которую можно изменить.");
            AddWelCard("СКРИНШОТЫ",
                "Выделите область мышью и сразу рисуйте на снимке: перо, маркер, стрелка,",
                "рамка, текст и размытие. Снимок можно сохранить в PNG, JPG или PDF,",
                "скопировать, распечатать или отправить в Telegram и Discord.",
                "Быстрый снимок сразу сохраняет весь экран в папку. Сочетания клавиш",
                "для снимков по умолчанию не заданы: назначьте их на вкладке Скриншот.");
            AddWelCard("КАК ПОЛЬЗОВАТЬСЯ",
                "Выберите раздел слева, отметьте нужное и нажмите кнопку действия :)",
                "Порядок разделов можно менять: перетащите пункт меню или нажмите на нём правой кнопкой.",
                "Кнопка Стиль меняет оформление, кнопка ENG переключает язык интерфейса.");
            pageWel.Visible = false;
        }

        void AddWelCard(string title, params string[] lines)
        {
            GradientPanel c = MakeInfoCard(title, new List<string>(lines), null);
            welCards.Add(c);
            welHost.Controls.Add(c);
        }

        void LayoutWel()
        {
            if (welHost == null) return;
            int w = Math.Max(300, welHost.ClientSize.Width - UI.D(64));
            int y0 = welHost.AutoScrollPosition.Y;
            int y = y0;
            foreach (GradientPanel c in welCards)
            {
                c.Left = UI.D(32); c.Width = w; c.Top = y;
                y += c.Height + UI.D(10);
            }
            welHost.AutoScrollMinSize = new Size(0, y - y0 + UI.D(8));
        }

        void BuildStPage()
        {
            pageSt = new Panel();
            pageSt.Dock = DockStyle.Fill;
            pageSt.BackColor = Color.Transparent;
            content.Controls.Add(pageSt);

            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = UI.D(124);
            header.BackColor = Color.Transparent;
            Label t = MakeLabel("Автозагрузка", 20f, FontStyle.Bold, CStrong);
            t.Left = UI.D(32); t.Top = UI.D(14);
            Label sub = MakeLabel("Отключите лишнее, чтобы Windows загружалась быстрее. Нагрузка оценивается приблизительно.", 10.5f, FontStyle.Regular, CMuted);
            sub.Left = UI.D(34); sub.Top = UI.D(54);
            Label l1 = MakeLabel("●  Сильная нагрузка", 10.5f, FontStyle.Regular, Theme.C(30));
            Label l2 = MakeLabel("●  Средняя нагрузка", 10.5f, FontStyle.Regular, Theme.C(31));
            Label l3 = MakeLabel("●  Малая нагрузка", 10.5f, FontStyle.Regular, Theme.C(32));
            l1.Left = UI.D(34); l1.Top = UI.D(96);
            l2.Left = UI.D(230); l2.Top = UI.D(96);
            l3.Left = UI.D(420); l3.Top = UI.D(96);
            btnStRefresh = MakeBtn("Обновить", 0);
            btnStRefresh.Width = UI.D(140);
            btnStRefresh.Top = UI.D(44);
            btnStRefresh.Click += delegate { LoadSt(true); };
            header.Controls.Add(t); header.Controls.Add(sub);
            header.Controls.Add(l1); header.Controls.Add(l2); header.Controls.Add(l3);
            header.Controls.Add(btnStRefresh);
            header.Resize += delegate {
                btnStRefresh.Left = header.ClientSize.Width - UI.D(32) - btnStRefresh.Width;
                sub.MaximumSize = new Size(Math.Max(200, btnStRefresh.Left - UI.D(34) - UI.D(20)), 0);
            };
            pageSt.Controls.Add(header);

            stHost = new ScrollHost();
            stHost.UseSnapshot = true;
            stHost.Dock = DockStyle.Fill;
            stHost.BackColor = Color.Transparent;
            stHost.Resize += delegate { LayoutSt(); };
            pageSt.Controls.Add(stHost);
            stHost.BringToFront();

            stState = MakePill(Joke());
            stState.Left = UI.D(32); stState.Top = UI.D(6);
            stHost.Controls.Add(stState);
            pageSt.Visible = false;
        }

        void LayoutSt()
        {
            if (stHost == null) return;
            int w = Math.Max(300, stHost.ClientSize.Width - UI.D(64));
            int y0 = stHost.AutoScrollPosition.Y;
            int y = y0;
            foreach (GradientPanel c in stCards)
            {
                c.Left = UI.D(32); c.Width = w; c.Top = y;
                y += c.Height + UI.D(8);
            }
            stHost.AutoScrollMinSize = new Size(0, y - y0 + UI.D(8));
        }

        static Color ImpactColor(int impact)
        {
            return impact == 2 ? Theme.C(30) : (impact == 1 ? Theme.C(31) : Theme.C(32));
        }

        static string ImpactText(int impact)
        {
            return impact == 2 ? "Сильная нагрузка" : (impact == 1 ? "Средняя нагрузка" : "Малая нагрузка");
        }

        void UpdateStState(StartupItem it)
        {
            if (it.StateLabel == null) return;
            bool on = it.Sw.Checked;
            it.StateLabel.Text = on ? "Включено" : "Отключено";
            it.StateLabel.ForeColor = on ? Theme.C(32) : Theme.C(30);
        }

        GradientPanel MakeStCard(StartupItem it)
        {
            GradientPanel card = new GradientPanel();
            card.C1 = CCard1; card.C2 = CCard2; card.Angle = 0f;
            card.Height = UI.D(76);
            card.Paint += delegate(object o, PaintEventArgs e) {
                using (Pen pen = new Pen(CLine))
                    e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
            };
            Label dot = MakeLabel("●", 16f, FontStyle.Regular, ImpactColor(it.Impact));
            dot.Left = UI.D(16); dot.Top = UI.D(20);
            Label tl = MakeLabel(it.ShortName ?? it.Name, 11.5f, FontStyle.Bold, CStrong);
            tl.Left = UI.D(50); tl.Top = UI.D(8);
            Label dl = MakeLabel(it.Info ?? it.Desc, 9.5f, FontStyle.Regular, CMuted);
            stTip.SetToolTip(tl, it.Name + "\r\n" + it.Command + "\r\n" + it.SourceText);
            stTip.SetToolTip(dl, it.Name + "\r\n" + it.Command + "\r\n" + it.SourceText);
            dl.Left = UI.D(51); dl.Top = UI.D(32);
            Label il = MakeLabel(ImpactText(it.Impact) + " • " + it.ImpactNote, 9.5f, FontStyle.Regular, ImpactColor(it.Impact));
            il.Left = UI.D(51); il.Top = UI.D(53);
            ToggleSwitch sw = new ToggleSwitch();
            sw.Checked = it.Enabled;
            Label st = MakeLabel("Отключено", 9.5f, FontStyle.Regular, Theme.C(30));
            st.AutoSize = false;
            st.Width = UI.D(100); st.Height = UI.D(24);
            st.TextAlign = ContentAlignment.MiddleRight;
            it.Sw = sw; it.StateLabel = st;
            UpdateStState(it);
            sw.CheckedChanged += delegate {
                UpdateStState(it);
                if (stSuppress) return;
                try
                {
                    StartupManager.SetEnabled(it, sw.Checked);
                    status.Text = (sw.Checked ? "Автозагрузка включена: " : "Автозагрузка отключена: ") + it.Name;
                    AppendLog(status.Text);
                }
                catch (Exception ex)
                {
                    stSuppress = true; sw.Checked = !sw.Checked; stSuppress = false;
                    UpdateStState(it);
                    status.Text = "Ошибка: " + ex.Message;
                }
            };
            card.Controls.Add(dot); card.Controls.Add(tl); card.Controls.Add(dl); card.Controls.Add(il);
            card.Controls.Add(st); card.Controls.Add(sw);
            card.Resize += delegate {
                sw.Left = card.Width - UI.D(28) - sw.Width;
                sw.Top = (card.Height - sw.Height) / 2;
                st.Left = sw.Left - UI.D(12) - st.Width;
                st.Top = (card.Height - st.Height) / 2;
                int lim = Math.Max(UI.D(120), st.Left - UI.D(16));
                tl.AutoSize = false; tl.AutoEllipsis = true; tl.Height = UI.D(24); tl.Width = Math.Max(UI.D(80), lim - tl.Left);
                dl.AutoSize = false; dl.AutoEllipsis = true; dl.Height = UI.D(20); dl.Width = Math.Max(UI.D(80), lim - dl.Left);
            };
            return card;
        }

        void LoadSt(bool force)
        {
            if (stLoading || (stLoaded && !force)) return;
            stLoading = true;
            btnStRefresh.Enabled = false;
            stState.Text = Joke();
            stState.Visible = true;
            BackgroundWorker bw = new BackgroundWorker();
            bw.DoWork += delegate(object o, DoWorkEventArgs e) {
                try { e.Result = StartupManager.Collect(); }
                catch (Exception ex) { e.Result = ex.Message; }
            };
            bw.RunWorkerCompleted += delegate(object o, RunWorkerCompletedEventArgs e) {
                stLoading = false;
                if (!busy) btnStRefresh.Enabled = true;
                foreach (GradientPanel c in stCards) { stHost.Controls.Remove(c); c.Dispose(); }
                stCards.Clear();
                List<StartupItem> items = e.Result as List<StartupItem>;
                if (e.Error != null || items == null)
                {
                    stState.Text = "Не удалось получить список автозагрузки.";
                    return;
                }
                stItems = items;
                stSuppress = true;
                foreach (StartupItem it in items)
                {
                    GradientPanel card = MakeStCard(it);
                    stCards.Add(card);
                    stHost.Controls.Add(card);
                }
                stSuppress = false;
                stState.Text = "В автозагрузке пока ничего нет.";
                stState.Visible = items.Count == 0;
                stLoaded = true;
                stHost.AutoScrollPosition = new Point(0, 0);
                LayoutSt();
                AppendLog("Автозагрузка: найдено программ — " + items.Count + ".");
            };
            bw.RunWorkerAsync();
        }

        void BuildOptPage()
        {
            optTweaks = OptTweaks.Build();

            pageOpt = new Panel();
            pageOpt.Dock = DockStyle.Fill;
            pageOpt.BackColor = Color.Transparent;
            content.Controls.Add(pageOpt);

            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = UI.D(92);
            header.BackColor = Color.Transparent;
            Label t = MakeLabel("Оптимизация", 20f, FontStyle.Bold, CStrong);
            t.Left = UI.D(32); t.Top = UI.D(14);
            Label sub = MakeLabel("Настройка производительности для игр и повседневной работы. Пункты применяются сразу, для части нужна перезагрузка.", 10.5f, FontStyle.Regular, CMuted);
            sub.Left = UI.D(34); sub.Top = UI.D(54);
            header.Controls.Add(t);
            header.Controls.Add(sub);
            pageOpt.Controls.Add(header);

            optFooter = new Panel();
            optFooter.Dock = DockStyle.Bottom;
            optFooter.Height = UI.D(68);
            optFooter.BackColor = Color.Transparent;
            pageOpt.Controls.Add(optFooter);

            optHost = new ScrollHost();
            optHost.UseSnapshot = true;
            optHost.Dock = DockStyle.Fill;
            optHost.BackColor = Color.Transparent;
            optHost.Resize += delegate { LayoutOpt(); };
            pageOpt.Controls.Add(optHost);

            foreach (Tweak tw in optTweaks)
            {
                Tweak cur = tw;
                GradientPanel card = new GradientPanel();
                card.C1 = CCard1; card.C2 = CCard2; card.Angle = 0f;
                card.Height = UI.D(66);
                card.Paint += delegate(object o, PaintEventArgs e) {
                    using (Pen pen = new Pen(CLine))
                        e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
                };
                Label tl = MakeLabel(cur.Title, 11.5f, FontStyle.Bold, CStrong);
                tl.Left = UI.D(22); tl.Top = UI.D(10);
                Label dl = MakeLabel(cur.Desc, 9.5f, FontStyle.Regular, CMuted);
                dl.Left = UI.D(23); dl.Top = UI.D(36);
                ToggleSwitch sw = new ToggleSwitch();
                Label st = MakeLabel("Отключено", 9.5f, FontStyle.Regular, Theme.C(30));
                st.AutoSize = false;
                st.Width = UI.D(100);
                st.Height = UI.D(24);
                st.TextAlign = ContentAlignment.MiddleRight;
                cur.Sw = sw; cur.StateLabel = st;
                sw.CheckedChanged += delegate {
                    UpdateStateLabel(cur);
                    if (optLoading) return;
                    try
                    {
                        if (sw.Checked) cur.On(); else cur.Off();
                        status.Text = "Сохранено: " + cur.Title;
                        AppendLog((sw.Checked ? "Включено: " : "Отключено: ") + cur.Title);
                    }
                    catch (Exception ex)
                    {
                        optLoading = true; sw.Checked = !sw.Checked; optLoading = false;
                        UpdateStateLabel(cur);
                        status.Text = "Ошибка: " + ex.Message;
                    }
                };
                card.Controls.Add(tl); card.Controls.Add(dl); card.Controls.Add(st); card.Controls.Add(sw);
                Action reflow = delegate {
                    sw.Left = card.Width - UI.D(28) - sw.Width;
                    st.Left = sw.Left - UI.D(12) - st.Width;
                    int lim = Math.Max(UI.D(140), st.Left - UI.D(16));
                    tl.AutoSize = false; tl.AutoEllipsis = true; tl.Height = UI.D(24); tl.Width = Math.Max(UI.D(80), lim - tl.Left);
                    int maxW = Math.Max(UI.D(120), lim - dl.Left);
                    dl.MaximumSize = new Size(maxW, 0);
                    int dh = dl.GetPreferredSize(new Size(maxW, 0)).Height;
                    int need = Math.Max(UI.D(66), dl.Top + dh + UI.D(12));
                    if (card.Height != need) card.Height = need;
                    sw.Top = (card.Height - sw.Height) / 2;
                    st.Top = (card.Height - st.Height) / 2;
                };
                card.Resize += delegate { reflow(); };
                dl.TextChanged += delegate { reflow(); };
                optCards.Add(card);
                optHost.Controls.Add(card);
            }

            btnOptAll = MakeBtn("Включить всё", 1);
            btnOptAll.Width = UI.D(190);
            btnOptAll.Click += delegate { SetAllOpt(true); };
            btnOptDef = MakeBtn("Вернуть по умолчанию", 0);
            btnOptDef.Width = UI.D(240);
            btnOptDef.Click += delegate { SetAllOpt(false); };
            optFooter.Controls.Add(btnOptAll);
            optFooter.Controls.Add(btnOptDef);
            optFooter.Resize += delegate { LayoutOptFooter(); };
            optFooter.SizeChanged += delegate { LayoutOptFooter(); };
            pageOpt.VisibleChanged += delegate { LayoutOptFooter(); };
            LayoutOptFooter();

            optHost.BringToFront();
            pageOpt.Visible = false;
        }

        void LayoutOptFooter()
        {
            if (optFooter == null || btnOptAll == null) return;
            int top = (optFooter.Height - btnOptAll.Height) / 2;
            btnOptAll.Left = UI.D(32); btnOptAll.Top = top;
            btnOptDef.Left = btnOptAll.Left + btnOptAll.Width + UI.D(12); btnOptDef.Top = top;
        }

        void LayoutOpt()
        {
            if (optHost == null) return;
            int w = Math.Max(300, optHost.ClientSize.Width - UI.D(64));
            int y0 = optHost.AutoScrollPosition.Y;
            int y = y0;
            foreach (GradientPanel c in optCards)
            {
                c.Left = UI.D(32); c.Width = w; c.Top = y;
                y += c.Height + UI.D(8);
            }
            optHost.AutoScrollMinSize = new Size(0, y - y0 + UI.D(8));
        }

        bool optLoadBusy, expLoadBusy;

        void LoadTweaksAsync(List<Tweak> src, bool opt)
        {
            if (opt ? optLoadBusy : expLoadBusy) return;
            if (opt) optLoadBusy = true; else expLoadBusy = true;
            Tweak[] list = src.ToArray();
            ThreadPool.QueueUserWorkItem(delegate {
                bool[] res = new bool[list.Length];
                for (int i = 0; i < list.Length; i++)
                {
                    try { res[i] = list[i].IsOn(); } catch { res[i] = false; }
                }
                try
                {
                    BeginInvoke(new MethodInvoker(delegate {
                        if (opt) optLoading = true; else expLoading = true;
                        for (int i = 0; i < list.Length; i++)
                        {
                            list[i].Sw.Checked = res[i];
                            UpdateStateLabel(list[i]);
                        }
                        if (opt) { optLoading = false; optLoadBusy = false; }
                        else { expLoading = false; expLoadBusy = false; }
                    }));
                }
                catch { if (opt) optLoadBusy = false; else expLoadBusy = false; }
            });
        }

        void LoadOpt()
        {
            LoadTweaksAsync(optTweaks, true);
        }

        void SetAllOpt(bool on)
        {
            int errors = 0;
            optLoading = true;
            foreach (Tweak t in optTweaks)
            {
                try { if (on) t.On(); else t.Off(); t.Sw.Checked = on; }
                catch { errors++; }
                UpdateStateLabel(t);
            }
            optLoading = false;
            string msg = on ? "Все пункты включены." : "Все пункты возвращены по умолчанию.";
            if (errors > 0) msg += " Ошибок: " + errors + ".";
            status.Text = msg;
            AppendLog(msg);
        }


        void BuildExpPage()
        {
            tweaks = ExplorerTweaks.Build();

            pageExp = new Panel();
            pageExp.Dock = DockStyle.Fill;
            pageExp.BackColor = Color.Transparent;
            content.Controls.Add(pageExp);

            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = UI.D(92);
            header.BackColor = Color.Transparent;
            Label t = MakeLabel("Настройка проводника", 20f, FontStyle.Bold, CStrong);
            t.Left = UI.D(32); t.Top = UI.D(14);
            Label sub = MakeLabel("Каждый пункт применяется сразу. Чтобы изменения вступили в силу, перезапустите Проводник.", 10.5f, FontStyle.Regular, CMuted);
            sub.Left = UI.D(34); sub.Top = UI.D(54);
            header.Controls.Add(t);
            header.Controls.Add(sub);
            pageExp.Controls.Add(header);

            expFooter = new Panel();
            expFooter.Dock = DockStyle.Bottom;
            expFooter.Height = UI.D(68);
            expFooter.BackColor = Color.Transparent;
            pageExp.Controls.Add(expFooter);

            expHost = new ScrollHost();
            expHost.UseSnapshot = true;
            expHost.Dock = DockStyle.Fill;
            expHost.BackColor = Color.Transparent;
            expHost.Resize += delegate { LayoutExp(); };
            pageExp.Controls.Add(expHost);

            expPrev = new ExpPreview();
            expHost.Controls.Add(expPrev);

            foreach (Tweak tw in tweaks)
            {
                Tweak cur = tw;
                GradientPanel card = new GradientPanel();
                card.C1 = CCard1; card.C2 = CCard2; card.Angle = 0f;
                card.Height = UI.D(66);
                card.Paint += delegate(object o, PaintEventArgs e) {
                    using (Pen pen = new Pen(CLine))
                        e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
                };
                Label tl = MakeLabel(cur.Title, 11.5f, FontStyle.Bold, CStrong);
                tl.Left = UI.D(22); tl.Top = UI.D(10);
                Label dl = MakeLabel(cur.Desc, 9.5f, FontStyle.Regular, CMuted);
                dl.Left = UI.D(23); dl.Top = UI.D(36);
                ToggleSwitch sw = new ToggleSwitch();
                Label st = MakeLabel("Отключено", 9.5f, FontStyle.Regular, Theme.C(30));
                st.AutoSize = false;
                st.Width = UI.D(100);
                st.Height = UI.D(24);
                st.TextAlign = ContentAlignment.MiddleRight;
                cur.Sw = sw; cur.StateLabel = st;
                sw.CheckedChanged += delegate {
                    UpdateStateLabel(cur);
                    if (expLoading) return;
                    try
                    {
                        if (sw.Checked) cur.On(); else cur.Off();
                        ExplorerTweaks.Notify();
                        status.Text = "Сохранено: " + cur.Title;
                        AppendLog((sw.Checked ? "Включено: " : "Отключено: ") + cur.Title);
                    }
                    catch (Exception ex)
                    {
                        expLoading = true; sw.Checked = !sw.Checked; expLoading = false;
                        UpdateStateLabel(cur);
                        status.Text = "Ошибка: " + ex.Message;
                    }
                };
                card.Controls.Add(tl); card.Controls.Add(dl); card.Controls.Add(st); card.Controls.Add(sw);
                Action reflow = delegate {
                    sw.Left = card.Width - UI.D(28) - sw.Width;
                    st.Left = sw.Left - UI.D(12) - st.Width;
                    int lim = Math.Max(UI.D(140), st.Left - UI.D(16));
                    tl.AutoSize = false; tl.AutoEllipsis = true; tl.Height = UI.D(24); tl.Width = Math.Max(UI.D(80), lim - tl.Left);
                    int maxW = Math.Max(UI.D(120), lim - dl.Left);
                    dl.MaximumSize = new Size(maxW, 0);
                    int dh = dl.GetPreferredSize(new Size(maxW, 0)).Height;
                    int need = Math.Max(UI.D(66), dl.Top + dh + UI.D(12));
                    if (card.Height != need) card.Height = need;
                    sw.Top = (card.Height - sw.Height) / 2;
                    st.Top = (card.Height - st.Height) / 2;
                };
                card.Resize += delegate { reflow(); };
                dl.TextChanged += delegate { reflow(); };
                expCards.Add(card);
                expHost.Controls.Add(card);
            }

            btnExpAll = MakeBtn("Включить всё", 1);
            btnExpAll.Width = UI.D(190);
            btnExpAll.Click += delegate { SetAllTweaks(true); };
            btnExpDef = MakeBtn("Вернуть по умолчанию", 0);
            btnExpDef.Width = UI.D(240);
            btnExpDef.Click += delegate { SetAllTweaks(false); };
            btnExpRestart = MakeBtn("Перезапустить Проводник", 0);
            btnExpRestart.Width = UI.D(270);
            btnExpRestart.Click += delegate { RestartExplorer(); };
            expFooter.Controls.Add(btnExpAll);
            expFooter.Controls.Add(btnExpDef);
            expFooter.Controls.Add(btnExpRestart);
            expFooter.Resize += delegate { LayoutExpFooter(); };
            expFooter.SizeChanged += delegate { LayoutExpFooter(); };
            pageExp.VisibleChanged += delegate { LayoutExpFooter(); };
            LayoutExpFooter();

            expHost.BringToFront();
            pageExp.Visible = false;
        }

        void UpdateStateLabel(Tweak t)
        {
            if (t.StateLabel == null) return;
            bool on = t.Sw.Checked;
            t.StateLabel.Text = on ? "Включено" : "Отключено";
            t.StateLabel.ForeColor = on ? Theme.C(32) : Theme.C(30);
        }

        void LayoutExpFooter()
        {
            if (expFooter == null || btnExpAll == null) return;
            int top = (expFooter.Height - btnExpAll.Height) / 2;
            btnExpAll.Left = UI.D(32); btnExpAll.Top = top;
            btnExpDef.Left = btnExpAll.Left + btnExpAll.Width + UI.D(12); btnExpDef.Top = top;
            btnExpRestart.Left = btnExpDef.Left + btnExpDef.Width + UI.D(12); btnExpRestart.Top = top;
        }

        ExpPreview expPrev;

        void LayoutExp()
        {
            if (expHost == null) return;
            int w = Math.Max(300, expHost.ClientSize.Width - UI.D(64));
            int y0 = expHost.AutoScrollPosition.Y;
            int y = y0;
            if (expPrev != null) { expPrev.Left = UI.D(32); expPrev.Width = w; expPrev.Top = y; y += expPrev.Height + UI.D(10); }
            foreach (GradientPanel c in expCards)
            {
                c.Left = UI.D(32); c.Width = w; c.Top = y;
                y += c.Height + UI.D(8);
            }
            expHost.AutoScrollMinSize = new Size(0, y - y0 + UI.D(8));
        }

        void LoadExp()
        {
            LoadTweaksAsync(tweaks, false);
        }

        void SetAllTweaks(bool on)
        {
            int errors = 0;
            expLoading = true;
            foreach (Tweak t in tweaks)
            {
                try { if (on) t.On(); else t.Off(); t.Sw.Checked = on; }
                catch { errors++; }
                UpdateStateLabel(t);
            }
            expLoading = false;
            ExplorerTweaks.Notify();
            string msg = on ? "Все пункты включены." : "Все пункты возвращены по умолчанию.";
            if (errors > 0) msg += " Ошибок: " + errors + ".";
            status.Text = msg;
            AppendLog(msg);
        }

        void RestartExplorer()
        {
            RunJob("Перезапуск Проводника", delegate(ProgressCb cb) {
                cb(10, "Закрываю Проводник");
                Fs.RunHidden("taskkill.exe", "/f /im explorer.exe", true);
                cb(40, "Жду запуска Проводника");
                bool up = false;
                for (int i = 0; i < 16; i++)
                {
                    Thread.Sleep(500);
                    if (Process.GetProcessesByName("explorer").Length > 0) { up = true; break; }
                    cb(40 + i * 3, "Жду запуска Проводника");
                }
                if (!up) { try { Process.Start("explorer.exe"); } catch { } }
                cb(100, "Готово");
                return "Проводник перезапущен.";
            });
        }

        int curPage;

        void SyncTimers()
        {
            bool vis = Visible && WindowState != FormWindowState.Minimized;
            if (monTimer != null) { if (vis && curPage == 7) { if (!monTimer.Enabled) monTimer.Start(); } else monTimer.Stop(); }
            if (cfgLiveTimer == null && cfgDiag != null)
            {
                cfgLiveTimer = new System.Windows.Forms.Timer();
                cfgLiveTimer.Interval = 3000;
                cfgLiveTimer.Tick += delegate { CfgLiveTick(); };
            }
            if (cfgLiveTimer != null) { if (vis && curPage == 3) { if (!cfgLiveTimer.Enabled) { cfgLiveTimer.Start(); CfgLiveTick(); } } else cfgLiveTimer.Stop(); }
            if (pfTimer != null) { if (vis && curPage == 10) { if (!pfTimer.Enabled) pfTimer.Start(); } else pfTimer.Stop(); }
        }

        void SetPage(int i)
        {
            pageWel.Visible = (i == 0);
            pageClean.Visible = (i == 1);
            pageNet.Visible = (i == 2);
            pageCfg.Visible = (i == 3);
            pageExp.Visible = (i == 4);
            pageSt.Visible = (i == 5);
            pageOpt.Visible = (i == 6);
            if (pageMon != null) pageMon.Visible = (i == 7);
            if (pageScr != null) { pageScr.Visible = (i == 9); if (i == 9) LayoutScr(); }
            if (i == 10 && pagePf == null) { BuildPfPage(); AttachDrag(pagePf); }
            curPage = i;
            Settings.LastPage = i;
            SaveLater();
            if (pagePf != null)
            {
                pagePf.Visible = (i == 10);
                if (i == 10) { LayoutPf(); PfLoad(); }
                if (pfTimer == null) { pfTimer = new System.Windows.Forms.Timer(); pfTimer.Interval = 3000; pfTimer.Tick += delegate { PfTick(); }; }
                if (i == 10) pfTimer.Start(); else pfTimer.Stop();
            }
            if (pageOv != null) { pageOv.Visible = (i == 8); if (i == 8) { SyncOvSwitches(); LayoutOv(); } }
            if (monTimer != null)
            {
                if (i == 7) { monTick = 0; monTimer.Start(); MonTick(); }
                else monTimer.Stop();
            }
            for (int n = 0; n < navs.Count; n++)
            {
                navs[n].Active = (n == i);
                navs[n].ForeColor = (n == i) ? CAccent : CText;
                navs[n].Invalidate();
            }
            if (i == 0) LayoutWel();
            if (i == 1) LayoutClean();
            if (i == 3) LoadCfg(false);
            if (i == 4) { LoadExp(); LayoutExp(); }
            if (i == 5) { LoadSt(false); LayoutSt(); }
            if (i == 6) { LoadOpt(); LayoutOpt(); }
            SyncTimers();
        }

        static string Summary(string r)
        {
            if (r == null) return "Завершено";
            string[] lines = r.Replace("\r", "").Split('\n');
            foreach (string l in lines) if (l.StartsWith("Освобождено") || l.StartsWith("Ошибка")) return l;
            return lines.Length > 0 && lines[0].Length > 0 ? lines[0] : "Завершено";
        }

        void SetBusy(bool v)
        {
            busy = v;
            foreach (GradButton b in allBtns) b.Enabled = !v;
        }

        void RunJob(string title, Func<ProgressCb, string> work)
        {
            RunJob(title, work, null);
        }

        void RunJob(string title, Func<ProgressCb, string> work, Action<string> onDone)
        {
            SetBusy(true);
            bar.Value = 0;
            lastLabel = "";
            status.Text = "Работаю, это займёт немного времени...";
            AppendLog("Старт: " + title);
            BackgroundWorker bw = new BackgroundWorker();
            bw.WorkerReportsProgress = true;
            bw.DoWork += delegate(object s, DoWorkEventArgs e) {
                ProgressCb cb = delegate(int p, string l) {
                    if (p < 0) p = 0;
                    if (p > 100) p = 100;
                    bw.ReportProgress(p, l);
                };
                try { e.Result = work(cb); }
                catch (Exception ex) { e.Result = "Ошибка: " + ex.Message; }
            };
            bw.ProgressChanged += delegate(object s, ProgressChangedEventArgs e) {
                bar.Value = e.ProgressPercentage;
                string lab = Convert.ToString(e.UserState);
                status.Text = string.Format("{0}%   {1}", e.ProgressPercentage, lab);
                if (lab != lastLabel && !lab.StartsWith("Загрузка"))
                {
                    lastLabel = lab;
                    AppendLog(lab);
                }
            };
            bw.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs e) {
                SetBusy(false);
                string r = e.Error != null ? "Ошибка: " + e.Error.Message : Convert.ToString(e.Result);
                status.Text = Summary(r);
                AppendLog("Итог:\r\n" + r.Replace("\r\n", "\r\n            "));
                if (onDone != null) onDone(r);
            };
            bw.RunWorkerAsync();
        }
    }
}
