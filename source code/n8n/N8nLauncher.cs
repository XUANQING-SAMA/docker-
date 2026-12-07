using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("n8n 一键启动")]
[assembly: AssemblyDescription("启动 Docker 中的 n8n，打开 Edge 应用，并在应用关闭后停止容器")]
[assembly: AssemblyProduct("n8n Launcher")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

namespace N8nLauncher
{
    internal static class Program
    {
        private const string ParentMutexName = @"Local\N8nLauncher_Main_6C0E4C0F_9B7A_4B6E_9A3D_2F1C5D8E7A10";

        [STAThread]
        private static int Main(string[] args)
        {
            Log.Init();

            if (HasArg(args, "elevated-worker"))
            {
                return ElevatedWorkerMain(args);
            }

            bool silent = HasArg(args, "silent");
            bool noBrowser = HasArg(args, "no-browser") || HasArg(args, "nobrowser");

            Log.Write("=== 启动器启动，参数：" + string.Join(" ", args) + " ===");

            bool createdNew;
            using (var mutex = new Mutex(true, ParentMutexName, out createdNew))
            {
                if (!createdNew)
                {
                    Log.Write("已有启动器实例在运行，退出。");
                    if (!silent)
                    {
                        MessageBox.Show("n8n 启动器已经在运行。\n请查看任务栏右下角的 n8n 图标。", "n8n",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    return 0;
                }

                if (silent)
                {
                    return SilentRunner.Run(noBrowser);
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new LauncherForm(noBrowser));
                return 0;
            }
        }

        private static int ElevatedWorkerMain(string[] args)
        {
            string logFile = GetArg(args, "--log-file");
            if (!string.IsNullOrEmpty(logFile))
            {
                Log.UseFile(logFile);
            }

            int parentPid = GetIntArg(args, "--parent-pid", 0);
            string sessionDir = GetArg(args, "--session-dir");

            Log.Write("[worker] 管理员工作进程启动，父进程 PID=" + parentPid + "，会话目录=" + sessionDir);

            if (!Elevation.IsElevated())
            {
                Log.Write("[worker] 没有获得管理员权限，退出。");
                return 2;
            }

            if (parentPid <= 0 || string.IsNullOrEmpty(sessionDir))
            {
                Log.Write("[worker] 缺少 --parent-pid 或 --session-dir 参数，退出。");
                return 2;
            }

            try
            {
                Directory.CreateDirectory(sessionDir);
            }
            catch (Exception ex)
            {
                Log.Write("[worker] 无法创建会话目录：" + ex.Message);
                return 2;
            }

            try
            {
                var config = new LauncherConfig(AppDomain.CurrentDomain.BaseDirectory);
                var worker = new N8nWorker(config, delegate(string text)
                {
                    Log.Write("[worker][状态] " + text);
                });

                string error;
                if (!worker.Start(out error))
                {
                    SessionFiles.WriteError(sessionDir, error);
                    Log.Write("[worker] 启动 n8n 失败：" + error);
                    return 1;
                }

                SessionFiles.WriteFlag(sessionDir, "ready.flag");
                Log.Write("[worker] n8n 已就绪，等待停止信号。");

                worker.WaitForStop(parentPid, sessionDir);

                Log.Write("[worker] 收到停止信号，开始停止 n8n 容器。");
                if (!worker.Stop(out error))
                {
                    SessionFiles.WriteError(sessionDir, error);
                    Log.Write("[worker] 停止 n8n 失败：" + error);
                    return 3;
                }

                SessionFiles.WriteFlag(sessionDir, "stopped.flag");
                Log.Write("[worker] n8n 容器已停止，工作进程退出。");
                return 0;
            }
            catch (Exception ex)
            {
                SessionFiles.WriteError(sessionDir, "管理员工作进程异常：" + ex.Message);
                Log.Write("[worker] 异常：" + ex);
                return 1;
            }
        }

        private static bool HasArg(string[] args, string name)
        {
            foreach (string arg in args)
            {
                string value = arg.Trim().TrimStart('-', '/').ToLowerInvariant();
                if (value == name) return true;
            }
            return false;
        }

        private static string GetArg(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1].Trim().Trim('"');
                }
            }
            return null;
        }

        private static int GetIntArg(string[] args, string name, int defaultValue)
        {
            string value = GetArg(args, name);
            int result;
            if (!string.IsNullOrEmpty(value) && int.TryParse(value, out result)) return result;
            return defaultValue;
        }
    }

    internal static class Log
    {
        private static readonly object Gate = new object();
        public static string DirectoryPath { get; private set; }
        public static string FilePath { get; private set; }

        static Log()
        {
            ConfigureDefault();
        }

        private static void ConfigureDefault()
        {
            string custom = Environment.GetEnvironmentVariable("N8N_LAUNCHER_LOG");
            if (!string.IsNullOrEmpty(custom))
            {
                FilePath = Path.GetFullPath(custom);
                DirectoryPath = Path.GetDirectoryName(FilePath);
            }
            else
            {
                DirectoryPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "N8nLauncher");
                FilePath = Path.Combine(DirectoryPath, "launcher.log");
            }
        }

        public static void UseFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            FilePath = Path.GetFullPath(path);
            DirectoryPath = Path.GetDirectoryName(FilePath);
            Init();
        }

        public static void Init()
        {
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 1024 * 1024)
                {
                    string old = FilePath + ".old";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(FilePath, old);
                }
            }
            catch
            {
            }
        }

        public static void Write(string message)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(DirectoryPath);
                    File.AppendAllText(FilePath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch
            {
            }
        }
    }

    internal sealed class LauncherConfig
    {
        public string ComposeDir;
        public string Url;
        public string AppId;
        public string Profile;
        public string DockerDesktop;
        public string DockerCli;
        public string EdgeProxy;
        public string EdgeExe;

        private bool _urlConfigured;

        public LauncherConfig(string baseDir)
        {
            ComposeDir = FindComposeDir(baseDir);
            Url = "http://localhost:5678/";
            AppId = "ccddblaphiekmnpepigegcjklfagmbmf";
            Profile = "Default";
            DockerDesktop = FindDockerDesktop();
            DockerCli = FindDockerCli();
            EdgeProxy = FindEdgeProxy();
            EdgeExe = FindEdgeExe();

            LoadIni(Path.Combine(baseDir, "N8nLauncher.ini"));

            string envCompose = Environment.GetEnvironmentVariable("N8N_COMPOSE_DIR");
            if (!string.IsNullOrEmpty(envCompose)) ComposeDir = envCompose;

            string envUrl = Environment.GetEnvironmentVariable("N8N_URL");
            if (!string.IsNullOrEmpty(envUrl))
            {
                Url = envUrl;
                _urlConfigured = true;
            }

            string envAppId = Environment.GetEnvironmentVariable("N8N_APP_ID");
            if (!string.IsNullOrEmpty(envAppId)) AppId = envAppId;

            string envDockerCli = Environment.GetEnvironmentVariable("N8N_DOCKER_CLI");
            if (!string.IsNullOrEmpty(envDockerCli)) DockerCli = envDockerCli;

            if (!IsComposeDir(ComposeDir)) ComposeDir = FindComposeDir(baseDir);

            if (!_urlConfigured && !string.IsNullOrEmpty(ComposeDir))
            {
                string detected = DetectUrl(ComposeDir);
                if (!string.IsNullOrEmpty(detected)) Url = detected;
            }

            Log.Write("配置：ComposeDir=" + (ComposeDir ?? "(未找到)"));
            Log.Write("配置：Url=" + Url + "，AppId=" + AppId + "，Profile=" + Profile);
            Log.Write("配置：DockerCli=" + DockerCli);
            Log.Write("配置：DockerDesktop=" + DockerDesktop);
            Log.Write("配置：EdgeProxy=" + EdgeProxy);
            Log.Write("配置：EdgeExe=" + EdgeExe);
        }

        private void LoadIni(string path)
        {
            try
            {
                if (!File.Exists(path)) return;

                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;

                    int index = line.IndexOf('=');
                    if (index <= 0) continue;

                    string key = line.Substring(0, index).Trim().ToLowerInvariant();
                    string value = line.Substring(index + 1).Trim().Trim('"');
                    value = Environment.ExpandEnvironmentVariables(value);

                    switch (key)
                    {
                        case "composedir":
                            ComposeDir = value;
                            break;
                        case "url":
                            Url = value;
                            _urlConfigured = true;
                            break;
                        case "appid":
                            AppId = value;
                            break;
                        case "profile":
                            Profile = value;
                            break;
                        case "dockerdesktop":
                            DockerDesktop = value;
                            break;
                        case "dockercli":
                            DockerCli = value;
                            break;
                        case "edgeproxy":
                            EdgeProxy = value;
                            break;
                        case "edgeexe":
                            EdgeExe = value;
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("读取 N8nLauncher.ini 失败：" + ex.Message);
            }
        }

        private static string FindComposeDir(string baseDir)
        {
            var candidates = new List<string>();

            string home = Environment.GetEnvironmentVariable("N8N_HOME");
            if (!string.IsNullOrEmpty(home))
            {
                candidates.Add(home);
                candidates.Add(Path.Combine(home, "docker"));
            }

            candidates.Add(Path.Combine(baseDir, "n8n", "docker"));
            candidates.Add(Path.Combine(baseDir, "..", "n8n", "docker"));
            candidates.Add(Path.Combine(baseDir, "..", "..", "n8n", "docker"));
            candidates.Add(@"D:\n8n");
            candidates.Add(@"E:\n8n");
            candidates.Add(@"C:\n8n");
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "n8n"));

            foreach (string candidate in candidates)
            {
                try
                {
                    if (IsComposeDir(candidate)) return Path.GetFullPath(candidate);
                }
                catch
                {
                }
            }
            return null;
        }

        internal static bool IsComposeDir(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            return File.Exists(Path.Combine(dir, "docker-compose.yaml")) ||
                   File.Exists(Path.Combine(dir, "docker-compose.yml"));
        }

        private static string DetectUrl(string composeDir)
        {
            try
            {
                string envFile = Path.Combine(composeDir, ".env");
                if (!File.Exists(envFile)) return null;

                int port = 0;
                foreach (string raw in File.ReadAllLines(envFile))
                {
                    string line = raw.Trim();
                    if (!line.StartsWith("EXPOSE_NGINX_PORT=", StringComparison.OrdinalIgnoreCase)) continue;
                    string value = line.Substring("EXPOSE_NGINX_PORT=".Length).Trim().Trim('"');
                    int.TryParse(value, out port);
                }
                if (port > 0 && port <= 65535) return "http://localhost:" + port + "/";
            }
            catch
            {
            }
            return null;
        }

        private static string FindDockerDesktop()
        {
            var candidates = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Programs\DockerDesktop\Docker Desktop.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    @"Docker\Docker\Docker Desktop.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    @"Docker\Docker\Docker Desktop.exe")
            };

            string appPath = ReadAppPath("Docker Desktop.exe");
            if (!string.IsNullOrEmpty(appPath)) candidates.Insert(0, appPath);

            foreach (string candidate in candidates)
            {
                try
                {
                    if (File.Exists(candidate)) return candidate;
                }
                catch
                {
                }
            }
            return candidates[0];
        }

        private static string FindDockerCli()
        {
            var candidates = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Programs\DockerDesktop\resources\bin\docker.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    @"Docker\Docker\resources\bin\docker.exe")
            };

            foreach (string candidate in candidates)
            {
                try
                {
                    if (File.Exists(candidate)) return candidate;
                }
                catch
                {
                }
            }

            return FindOnPath("docker.exe");
        }

        private static string FindEdgeProxy()
        {
            var candidates = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    @"Microsoft\Edge\Application\msedge_proxy.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    @"Microsoft\Edge\Application\msedge_proxy.exe")
            };

            string appPath = ReadAppPath("msedge.exe");
            if (!string.IsNullOrEmpty(appPath))
            {
                try
                {
                    candidates.Insert(0, Path.Combine(Path.GetDirectoryName(appPath), "msedge_proxy.exe"));
                }
                catch
                {
                }
            }

            foreach (string candidate in candidates)
            {
                try
                {
                    if (File.Exists(candidate)) return candidate;
                }
                catch
                {
                }
            }
            return null;
        }

        private static string FindEdgeExe()
        {
            var candidates = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    @"Microsoft\Edge\Application\msedge.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    @"Microsoft\Edge\Application\msedge.exe")
            };

            string appPath = ReadAppPath("msedge.exe");
            if (!string.IsNullOrEmpty(appPath)) candidates.Insert(0, appPath);

            foreach (string candidate in candidates)
            {
                try
                {
                    if (File.Exists(candidate)) return candidate;
                }
                catch
                {
                }
            }
            return null;
        }

        private static string ReadAppPath(string exeName)
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exeName))
                {
                    if (key != null)
                    {
                        string value = key.GetValue(null) as string;
                        if (!string.IsNullOrEmpty(value)) return value.Trim('"');
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static string FindOnPath(string exeName)
        {
            try
            {
                string path = Environment.GetEnvironmentVariable("PATH");
                if (string.IsNullOrEmpty(path)) return null;
                foreach (string dir in path.Split(';'))
                {
                    if (string.IsNullOrEmpty(dir)) continue;
                    try
                    {
                        string candidate = Path.Combine(dir.Trim(), exeName);
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
            return null;
        }
    }

    internal sealed class ContainerInfo
    {
        public string Name;
        public string State;

        public bool IsRunning
        {
            get { return string.Equals(State, "running", StringComparison.OrdinalIgnoreCase); }
        }
    }

    internal static class ProcessRunner
    {
        public static int Run(string fileName, string arguments, string workingDirectory,
            int timeoutMs, out string stdout, out string stderr)
        {
            var output = new StringBuilder();
            var error = new StringBuilder();

            var info = new ProcessStartInfo(fileName, arguments);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.StandardOutputEncoding = Encoding.UTF8;
            info.StandardErrorEncoding = Encoding.UTF8;
            if (!string.IsNullOrEmpty(workingDirectory)) info.WorkingDirectory = workingDirectory;

            using (var process = new Process())
            {
                process.StartInfo = info;
                process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data != null) output.AppendLine(e.Data);
                };
                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data != null) error.AppendLine(e.Data);
                };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                if (!process.WaitForExit(timeoutMs))
                {
                    try
                    {
                        process.Kill();
                    }
                    catch
                    {
                    }
                    try
                    {
                        process.WaitForExit(5000);
                    }
                    catch
                    {
                    }
                    stdout = output.ToString();
                    stderr = error.ToString();
                    return -1;
                }

                process.WaitForExit();
                stdout = output.ToString();
                stderr = error.ToString();
                return process.ExitCode;
            }
        }

        public static string Quote(string value)
        {
            if (value == null) return "\"\"";
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        public static string Tail(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            const int limit = 4000;
            if (value.Length <= limit) return value;
            return value.Substring(value.Length - limit);
        }
    }

    internal static class ServiceProbe
    {
        public static bool IsReady(string baseUrl, int timeoutMs)
        {
            string root = baseUrl.TrimEnd('/') + "/";
            string ping = baseUrl.TrimEnd('/') + "/healthz";
            return IsHttpStatus(ping, 200, timeoutMs, false) && IsHttpStatus(root, 200, timeoutMs, true);
        }

        private static bool IsHttpStatus(string url, int expectedStatus, int timeoutMs, bool followRedirects)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "GET";
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = timeoutMs;
                request.AllowAutoRedirect = followRedirects;
                request.UserAgent = "N8nLauncher/1.0";
                request.Proxy = null;

                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    return (int)response.StatusCode == expectedStatus;
                }
            }
            catch (WebException ex)
            {
                var response = ex.Response as HttpWebResponse;
                if (response != null)
                {
                    try
                    {
                        return (int)response.StatusCode == expectedStatus;
                    }
                    finally
                    {
                        response.Close();
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }
    }

    internal static class Elevation
    {
        public static bool IsElevated()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    var principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }
    }

    internal sealed class WindowInfo
    {
        public IntPtr Handle;
        public uint ProcessId;
        public string Title;
        public string ClassName;
        public bool Visible;
    }

    internal static class WindowUtil
    {
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        public static void SetWindowIcon(IntPtr handle, Icon bigIcon, Icon smallIcon)
        {
            if (handle == IntPtr.Zero) return;
            try
            {
                if (bigIcon != null)
                {
                    SendMessage(handle, 0x0080, (IntPtr)1, bigIcon.Handle);
                }
                if (smallIcon != null)
                {
                    SendMessage(handle, 0x0080, (IntPtr)0, smallIcon.Handle);
                    SendMessage(handle, 0x0080, (IntPtr)2, smallIcon.Handle);
                }
            }
            catch (Exception ex)
            {
                Log.Write("设置 n8n 窗口图标失败：" + ex.Message);
            }
        }

        public static bool IsAlive(IntPtr handle)
        {
            return handle != IntPtr.Zero && IsWindow(handle);
        }

        public static int HideWindowsForProcessName(string processName)
        {
            return SetWindowsState(processName, 0);
        }

        public static int MinimizeWindowsForProcessName(string processName)
        {
            return SetWindowsState(processName, 6);
        }

        private static int SetWindowsState(string processName, int command)
        {
            var ids = new HashSet<uint>();
            try
            {
                foreach (Process process in Process.GetProcessesByName(processName))
                {
                    try
                    {
                        ids.Add((uint)process.Id);
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }
            }
            catch
            {
                return 0;
            }

            if (ids.Count == 0) return 0;

            int changed = 0;
            foreach (WindowInfo info in GetTopLevelWindows())
            {
                if (!info.Visible) continue;
                if (!ids.Contains(info.ProcessId)) continue;
                if (ShowWindow(info.Handle, command)) changed++;
            }
            return changed;
        }

        public static HashSet<IntPtr> GetHandles()
        {
            var result = new HashSet<IntPtr>();
            foreach (WindowInfo info in GetTopLevelWindows()) result.Add(info.Handle);
            return result;
        }

        public static List<WindowInfo> GetTopLevelWindows()
        {
            var result = new List<WindowInfo>();
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                var title = new StringBuilder(1024);
                GetWindowText(hWnd, title, title.Capacity);
                var className = new StringBuilder(256);
                GetClassName(hWnd, className, className.Capacity);
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);

                var info = new WindowInfo();
                info.Handle = hWnd;
                info.ProcessId = pid;
                info.Title = title.ToString();
                info.ClassName = className.ToString();
                info.Visible = IsWindowVisible(hWnd);
                result.Add(info);
                return true;
            }, IntPtr.Zero);
            return result;
        }

        public static IntPtr FindNewEdgeWindow(HashSet<IntPtr> before, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                foreach (WindowInfo info in GetTopLevelWindows())
                {
                    if (before.Contains(info.Handle)) continue;
                    if (!info.Visible) continue;
                    if (!string.Equals(info.ClassName, "Chrome_WidgetWin_1", StringComparison.Ordinal)) continue;
                    if (!IsEdgeProcess(info.ProcessId)) continue;
                    if (string.IsNullOrEmpty(info.Title)) continue;
                    if (info.Title.IndexOf("Microsoft Edge", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (info.Title.IndexOf("还原页面", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (info.Title.IndexOf("Restore pages", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (info.Title.IndexOf("DeepSeek Harness", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (info.Title.IndexOf("n8n 一键启动", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (info.Title.IndexOf("n8n一键", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (info.Title.IndexOf("n8n", StringComparison.OrdinalIgnoreCase) < 0 &&
                        info.Title.IndexOf("localhost", StringComparison.OrdinalIgnoreCase) < 0 &&
                        info.Title.IndexOf("127.0.0.1", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    Log.Write("检测到新的 Edge 窗口：0x" + info.Handle.ToInt64().ToString("X") + " " + info.Title);
                    return info.Handle;
                }
                Thread.Sleep(500);
            }
            return IntPtr.Zero;
        }

        public static IntPtr FindExistingN8nWindow()
        {
            foreach (WindowInfo info in GetTopLevelWindows())
            {
                if (!info.Visible) continue;
                if (!string.Equals(info.ClassName, "Chrome_WidgetWin_1", StringComparison.Ordinal)) continue;
                if (!IsEdgeProcess(info.ProcessId)) continue;

                string title = (info.Title ?? "").Trim();
                if (title.IndexOf("Microsoft Edge", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (title.IndexOf("n8n 一键启动", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (title.IndexOf("n8n一键", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (title.IndexOf("DeepSeek Harness", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (title.IndexOf("n8n", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Log.Write("找到已打开的 n8n 窗口：0x" + info.Handle.ToInt64().ToString("X") + " " + title);
                    return info.Handle;
                }
            }
            return IntPtr.Zero;
        }

        private static bool IsEdgeProcess(uint processId)
        {
            try
            {
                using (Process process = Process.GetProcessById((int)processId))
                {
                    return string.Equals(process.ProcessName, "msedge", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
        }
    }

    internal static class AppLauncher
    {
        public static bool OpenAndFind(LauncherConfig config, Action<string> report,
            out IntPtr window, out string error)
        {
            window = IntPtr.Zero;
            error = null;

            HashSet<IntPtr> before = WindowUtil.GetHandles();

            report("正在打开 n8n 应用…");
            TryPwaAppMode(config);
            window = WindowUtil.FindNewEdgeWindow(before, 15000);

            if (window == IntPtr.Zero)
            {
                window = WindowUtil.FindExistingN8nWindow();
            }

            if (window == IntPtr.Zero)
            {
                Log.Write("PWA 模式没有产生新的应用窗口，尝试 Edge 通用应用模式。");
                TryEdgeAppMode(config);
                window = WindowUtil.FindNewEdgeWindow(before, 15000);
            }

            if (window == IntPtr.Zero)
            {
                window = WindowUtil.FindExistingN8nWindow();
            }

            if (window == IntPtr.Zero)
            {
                error = "未能检测到 n8n 应用窗口。\n请确认 Edge 中已安装 n8n 应用，并可通过 app-id 正常启动。";
                Log.Write(error);
                return false;
            }

            Log.Write("已锁定 n8n 应用窗口：0x" + window.ToInt64().ToString("X"));
            return true;
        }

        private static bool TryPwaAppMode(LauncherConfig config)
        {
            string arguments = "--profile-directory=" + config.Profile +
                               " --app-id=" + config.AppId +
                               " --app-url=" + ProcessRunner.Quote(config.Url) +
                               " --app-launch-source=4";

            try
            {
                if (!string.IsNullOrEmpty(config.EdgeProxy) && File.Exists(config.EdgeProxy))
                {
                    var info = new ProcessStartInfo(config.EdgeProxy, arguments);
                    info.UseShellExecute = true;
                    info.WorkingDirectory = Path.GetDirectoryName(config.EdgeProxy);
                    Process.Start(info);
                    Log.Write("已通过 msedge_proxy + app-id 启动 n8n PWA：" + config.AppId);
                    return true;
                }

                if (!string.IsNullOrEmpty(config.EdgeExe) && File.Exists(config.EdgeExe))
                {
                    var info = new ProcessStartInfo(config.EdgeExe, arguments);
                    info.UseShellExecute = false;
                    info.WorkingDirectory = Path.GetDirectoryName(config.EdgeExe);
                    Process.Start(info);
                    Log.Write("已通过 msedge + app-id 启动 n8n PWA：" + config.AppId);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Log.Write("PWA app-id 启动失败：" + ex.Message);
            }

            return false;
        }

        private static bool TryEdgeAppMode(LauncherConfig config)
        {
            if (string.IsNullOrEmpty(config.EdgeExe) || !File.Exists(config.EdgeExe)) return false;
            try
            {
                string arguments = "--profile-directory=" + config.Profile +
                                   " --app=" + ProcessRunner.Quote(config.Url);
                var info = new ProcessStartInfo(config.EdgeExe, arguments);
                info.UseShellExecute = false;
                info.WorkingDirectory = Path.GetDirectoryName(config.EdgeExe);
                Process.Start(info);
                Log.Write("已通过 Edge 应用模式打开 n8n：" + config.Url);
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("Edge 应用模式打开失败：" + ex.Message);
                return false;
            }
        }
    }

    internal sealed class DockerDesktopBackground : IDisposable
    {
        private volatile bool _stop;
        private Thread _thread;

        public static DockerDesktopBackground Start(string exePath, Action<string> report)
        {
            if (IsDockerDesktopRunning()) return null;
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                throw new Exception("未找到 Docker Desktop：\n" + exePath);
            }

            if (report != null) report("正在后台启动 Docker Desktop…");

            var info = new ProcessStartInfo(exePath);
            info.UseShellExecute = true;
            info.WorkingDirectory = Path.GetDirectoryName(exePath);

            Process.Start(info);
            Log.Write("已在后台启动 Docker Desktop，并开始隐藏其前端窗口：" + exePath);

            var hider = new DockerDesktopBackground();
            hider._thread = new Thread(hider.HideLoop);
            hider._thread.IsBackground = true;
            hider._thread.Start();
            return hider;
        }

        private void HideLoop()
        {
            var watch = Stopwatch.StartNew();
            bool loggedMinimize = false;
            bool loggedHide = false;

            while (!_stop && watch.Elapsed < TimeSpan.FromMinutes(5))
            {
                try
                {
                    if (watch.Elapsed < TimeSpan.FromSeconds(3))
                    {
                        int minimized = WindowUtil.MinimizeWindowsForProcessName("Docker Desktop");
                        if (minimized > 0 && !loggedMinimize)
                        {
                            loggedMinimize = true;
                            Log.Write("已最小化 Docker Desktop 前端窗口，等待引擎初始化。");
                        }
                    }
                    else
                    {
                        int hidden = WindowUtil.HideWindowsForProcessName("Docker Desktop");
                        if (hidden > 0 && !loggedHide)
                        {
                            loggedHide = true;
                            Log.Write("已隐藏 Docker Desktop 前端窗口。");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Write("隐藏 Docker Desktop 窗口失败：" + ex.Message);
                }
                Thread.Sleep(100);
            }
        }

        private static bool IsDockerDesktopRunning()
        {
            try
            {
                return Process.GetProcessesByName("Docker Desktop").Length > 0;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            _stop = true;
            try
            {
                if (_thread != null) _thread.Join(1000);
            }
            catch
            {
            }
            _thread = null;
        }
    }

    internal static class SessionFiles
    {
        public static void WriteFlag(string sessionDir, string name)
        {
            try
            {
                File.WriteAllText(Path.Combine(sessionDir, name), DateTime.Now.ToString("O"));
            }
            catch
            {
            }
        }

        public static void WriteError(string sessionDir, string message)
        {
            try
            {
                File.WriteAllText(Path.Combine(sessionDir, "error.txt"), message ?? "未知错误",
                    new UTF8Encoding(false));
            }
            catch
            {
            }
        }
    }

    internal sealed class N8nWorker
    {
        private readonly LauncherConfig _config;
        private readonly Action<string> _report;

        public N8nWorker(LauncherConfig config, Action<string> report)
        {
            _config = config;
            _report = report;
        }

        public bool Start(out string error)
        {
            error = null;
            try
            {
                Log.Write("[worker] 开始启动 Docker 与 n8n。");
                EnsureDocker();
                EnsureN8n();
                WaitUntilReady();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log.Write("[worker] 启动失败：" + ex);
                return false;
            }
        }

        public void WaitForStop(int parentPid, string sessionDir)
        {
            string stopFile = Path.Combine(sessionDir, "stop.flag");
            string heartbeatFile = Path.Combine(sessionDir, "heartbeat");

            while (true)
            {
                if (File.Exists(stopFile))
                {
                    Log.Write("[worker] 发现 stop.flag。");
                    return;
                }

                if (IsParentGone(parentPid, heartbeatFile))
                {
                    Log.Write("[worker] 父进程已退出或心跳超时。");
                    return;
                }

                Thread.Sleep(1000);
            }
        }

        private static bool IsParentGone(int parentPid, string heartbeatFile)
        {
            bool parentStateKnown = false;

            try
            {
                using (Process parent = Process.GetProcessById(parentPid))
                {
                    try
                    {
                        if (parent.HasExited) return true;
                        parentStateKnown = true;
                    }
                    catch
                    {
                        // 权限不足时不要误判为父进程已退出，继续用心跳判断。
                    }
                }
            }
            catch (ArgumentException)
            {
                return true;
            }
            catch
            {
            }

            // 能确认父进程还活着时，不用心跳判断，避免系统睡眠唤醒后误停容器。
            if (parentStateKnown) return false;

            try
            {
                if (File.Exists(heartbeatFile))
                {
                    DateTime last = File.GetLastWriteTimeUtc(heartbeatFile);
                    if (DateTime.UtcNow - last > TimeSpan.FromSeconds(60)) return true;
                }
            }
            catch
            {
            }

            return false;
        }

        public bool Stop(out string error)
        {
            error = null;
            try
            {
                StopN8n();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log.Write("[worker] 停止失败：" + ex);
                return false;
            }
        }

        private void EnsureDocker()
        {
            Report("正在检查 Docker 引擎…");

            if (EngineReady(10000))
            {
                Log.Write("[worker] Docker 引擎已就绪。");
                return;
            }

            if (string.IsNullOrEmpty(_config.DockerCli) ||
                (Path.IsPathRooted(_config.DockerCli) && !File.Exists(_config.DockerCli)))
            {
                throw new Exception("未找到 docker 命令。请确认 Docker Desktop 已正确安装。");
            }

            // 按需求不自动启动 Docker Desktop，只检查用户是否已经手动启动。
            if (!IsProcessRunning("Docker Desktop"))
            {
                throw new Exception("Docker Desktop 未运行。\n" +
                                    "请先手动启动 Docker Desktop，等待左下角显示 Engine running 后，再双击启动器。");
            }

            Report("Docker Desktop 正在启动，等待引擎就绪…");
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(90))
            {
                Thread.Sleep(2000);
                if (EngineReady(5000))
                {
                    Log.Write("[worker] Docker 引擎已就绪，等待 " + watch.Elapsed.TotalSeconds.ToString("0") + " 秒。");
                    return;
                }
                Report("正在等待 Docker 引擎就绪…（已等待 " + (int)watch.Elapsed.TotalSeconds + " 秒）");
            }

            throw new Exception("Docker 引擎在 90 秒内没有就绪。\n" +
                                "请确认 Docker Desktop 已启动并且左下角显示 Engine running 后重试。");
        }

        private bool EngineReady(int timeoutMs)
        {
            try
            {
                string stdout;
                string stderr;
                int code = ProcessRunner.Run(_config.DockerCli, "info --format \"{{.ServerVersion}}\"", null,
                    timeoutMs, out stdout, out stderr);
                return code == 0;
            }
            catch
            {
                return false;
            }
        }

        private void EnsureN8n()
        {
            Report("正在检查 n8n 容器…");

            if (ContainerExists("n8n"))
            {
                if (IsContainerRunning("n8n"))
                {
                    Log.Write("[worker] n8n 容器已在运行。");
                    return;
                }

                Report("正在启动 n8n 容器…");
                Log.Write("[worker] 执行 docker start n8n。");
                string stdout;
                string stderr;
                int code = ProcessRunner.Run(_config.DockerCli, "start n8n", null, 120000,
                    out stdout, out stderr);
                if (code != 0) throw new Exception("启动 n8n 容器失败：\n" + ProcessRunner.Tail(stderr + stdout));
                return;
            }

            if (LauncherConfig.IsComposeDir(_config.ComposeDir))
            {
                ComposeUp();
                return;
            }

            throw new Exception("未找到名为 n8n 的容器，也未找到 n8n 的 docker-compose 目录。\n" +
                                "请确认 n8n 已安装，或在 exe 同目录的 N8nLauncher.ini 中设置 ComposeDir。");
        }

        private List<ContainerInfo> GetProjectContainers()
        {
            bool ok;
            return GetProjectContainers(out ok);
        }

        private List<ContainerInfo> GetProjectContainers(out bool ok)
        {
            var result = new List<ContainerInfo>();
            ok = false;
            try
            {
                string stdout;
                string stderr;
                int code = ProcessRunner.Run(_config.DockerCli,
                    "ps -a --filter \"label=com.docker.compose.project=n8n\" --format \"{{.Names}}|{{.State}}\"",
                    null, 30000, out stdout, out stderr);
                if (code != 0)
                {
                    Log.Write("[worker] 查询 n8n 容器失败：" + ProcessRunner.Tail(stderr));
                    return result;
                }

                foreach (string line in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int index = line.IndexOf('|');
                    if (index <= 0) continue;
                    var item = new ContainerInfo();
                    item.Name = line.Substring(0, index).Trim();
                    item.State = line.Substring(index + 1).Trim();
                    result.Add(item);
                }
                ok = true;
            }
            catch (Exception ex)
            {
                Log.Write("[worker] 查询 n8n 容器异常：" + ex.Message);
            }
            return result;
        }

        private bool ContainerExists(string name)
        {
            try
            {
                string stdout;
                string stderr;
                int code = ProcessRunner.Run(_config.DockerCli, "inspect --type container " + ProcessRunner.Quote(name),
                    null, 30000, out stdout, out stderr);
                return code == 0;
            }
            catch
            {
                return false;
            }
        }

        private bool IsContainerRunning(string name)
        {
            try
            {
                string stdout;
                string stderr;
                int code = ProcessRunner.Run(_config.DockerCli,
                    "inspect --format \"{{.State.Running}}\" " + ProcessRunner.Quote(name),
                    null, 30000, out stdout, out stderr);
                return code == 0 && string.Equals(stdout.Trim(), "true", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private void ComposeUp()
        {
            Report("正在启动 n8n 容器…");
            Log.Write("[worker] 执行 docker compose up -d，目录：" + _config.ComposeDir);

            string stdout;
            string stderr;
            int code = ProcessRunner.Run(_config.DockerCli, "compose --ansi never -p n8n up -d",
                _config.ComposeDir, 600000, out stdout, out stderr);

            Log.Write("[worker] docker compose up 退出码：" + code);
            if (!string.IsNullOrEmpty(stdout)) Log.Write("[worker] compose up stdout：\n" + ProcessRunner.Tail(stdout));
            if (!string.IsNullOrEmpty(stderr)) Log.Write("[worker] compose up stderr：\n" + ProcessRunner.Tail(stderr));

            if (code != 0)
            {
                throw new Exception("n8n 容器启动失败（docker compose 退出码 " + code + "）。\n" +
                                    ProcessRunner.Tail(stderr + stdout));
            }
        }

        private void StartContainers(List<ContainerInfo> containers)
        {
            var order = new[]
            {
                "db", "redis", "sandbox", "ssrf_proxy", "weaviate", "plugin_daemon",
                "api", "worker_beat", "worker", "web", "nginx"
            };

            containers.Sort(delegate(ContainerInfo a, ContainerInfo b)
            {
                return Priority(a.Name, order).CompareTo(Priority(b.Name, order));
            });

            foreach (ContainerInfo container in containers)
            {
                if (container.IsRunning) continue;

                Report("正在启动 " + container.Name + "…");
                string stdout;
                string stderr;
                int code = ProcessRunner.Run(_config.DockerCli, "start " + ProcessRunner.Quote(container.Name),
                    null, 120000, out stdout, out stderr);
                if (code != 0)
                {
                    throw new Exception("启动容器 " + container.Name + " 失败：\n" +
                                        ProcessRunner.Tail(stderr + stdout));
                }
            }
        }

        private static int Priority(string name, string[] order)
        {
            for (int i = 0; i < order.Length; i++)
            {
                if (name.IndexOf("-" + order[i] + "-", StringComparison.OrdinalIgnoreCase) >= 0) return i;
            }
            return order.Length;
        }

        private void WaitUntilReady()
        {
            Report("正在等待 n8n 服务就绪…");
            Log.Write("[worker] 等待服务就绪：" + _config.Url);

            var watch = Stopwatch.StartNew();
            int lastShown = -1;

            while (watch.Elapsed < TimeSpan.FromMinutes(6))
            {
                if (ServiceProbe.IsReady(_config.Url, 3000))
                {
                    Log.Write("[worker] n8n 服务已就绪，用时 " + watch.Elapsed.TotalSeconds.ToString("0.0") + " 秒。");
                    return;
                }

                Thread.Sleep(2000);
                int seconds = (int)watch.Elapsed.TotalSeconds;

                if (seconds / 5 != lastShown)
                {
                    Report("正在等待 n8n 服务就绪…（已等待 " + seconds + " 秒）");
                    lastShown = seconds / 5;
                }
            }

            throw new Exception("n8n 容器已经启动，但 " + _config.Url + " 在 6 分钟内没有响应。\n" +
                                "请打开 Docker Desktop，查看 n8n 容器的日志。");
        }

        private void TryRecoverNginx()
        {
            try
            {
                bool queryOk;
                List<ContainerInfo> containers = GetProjectContainers(out queryOk);
                if (!queryOk) return;

                ContainerInfo nginx = null;
                ContainerInfo pluginDaemon = null;
                foreach (ContainerInfo container in containers)
                {
                    if (container.Name.IndexOf("-nginx-", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        nginx = container;
                    }
                    if (container.Name.IndexOf("-plugin_daemon-", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        pluginDaemon = container;
                    }
                }

                if (nginx == null || nginx.IsRunning) return;

                if (pluginDaemon != null && !pluginDaemon.IsRunning)
                {
                    Log.Write("[worker] plugin_daemon 未运行，先启动它，再重试 nginx。");
                    string pluginOut;
                    string pluginErr;
                    int pluginCode = ProcessRunner.Run(_config.DockerCli,
                        "start " + ProcessRunner.Quote(pluginDaemon.Name), null, 60000,
                        out pluginOut, out pluginErr);
                    Log.Write("[worker] 启动 plugin_daemon 退出码：" + pluginCode);
                    if (pluginCode != 0)
                    {
                        Log.Write("[worker] 启动 plugin_daemon 失败：" + ProcessRunner.Tail(pluginErr));
                        return;
                    }
                    Thread.Sleep(2000);
                }

                Log.Write("[worker] nginx 未运行，尝试重新启动：" + nginx.Name);
                string stdout;
                string stderr;
                int code = ProcessRunner.Run(_config.DockerCli,
                    "start " + ProcessRunner.Quote(nginx.Name), null, 60000,
                    out stdout, out stderr);
                Log.Write("[worker] 重启 nginx 退出码：" + code);
                if (code != 0) Log.Write("[worker] 重启 nginx 失败：" + ProcessRunner.Tail(stderr + stdout));
                else Thread.Sleep(2000);
            }
            catch (Exception ex)
            {
                Log.Write("[worker] 自动恢复 nginx 异常：" + ex.Message);
            }
        }

        private void StopN8n()
        {
            Report("正在停止 n8n 容器…");

            if (!EngineReady(5000))
            {
                Log.Write("[worker] Docker 引擎已不可用，n8n 容器已随引擎停止。");
                return;
            }

            if (!ContainerExists("n8n"))
            {
                Log.Write("[worker] 未找到 n8n 容器，无需停止。");
                return;
            }

            if (!IsContainerRunning("n8n"))
            {
                Log.Write("[worker] n8n 容器已经是停止状态。");
                return;
            }

            Log.Write("[worker] 执行 docker stop n8n。");
            string stdout;
            string stderr;
            int code = ProcessRunner.Run(_config.DockerCli, "stop n8n", null, 180000,
                out stdout, out stderr);
            Log.Write("[worker] docker stop 退出码：" + code);
            if (!string.IsNullOrEmpty(stderr)) Log.Write("[worker] docker stop stderr：\n" + ProcessRunner.Tail(stderr));

            if (code != 0) throw new Exception("停止 n8n 容器失败：\n" + ProcessRunner.Tail(stderr + stdout));
            if (IsContainerRunning("n8n")) throw new Exception("执行 docker stop 后 n8n 容器仍在运行。");

            Log.Write("[worker] n8n 容器已停止。");
        }

        private void StopContainersByName(List<ContainerInfo> containers)
        {
            var names = new StringBuilder();
            foreach (ContainerInfo container in containers)
            {
                names.Append(ProcessRunner.Quote(container.Name)).Append(' ');
            }
            if (names.Length == 0) return;

            Report("正在停止 n8n 容器…");
            string stdout;
            string stderr;
            int code = ProcessRunner.Run(_config.DockerCli, "stop " + names.ToString().Trim(), null,
                180000, out stdout, out stderr);
            Log.Write("[worker] docker stop 退出码：" + code);
            if (!string.IsNullOrEmpty(stderr)) Log.Write("[worker] docker stop stderr：\n" + ProcessRunner.Tail(stderr));
            if (code != 0) throw new Exception("停止 n8n 容器失败：\n" + ProcessRunner.Tail(stderr + stdout));
        }

        private static bool AnyRunning(List<ContainerInfo> containers)
        {
            foreach (ContainerInfo container in containers)
            {
                if (container.IsRunning) return true;
            }
            return false;
        }

        private static bool IsProcessRunning(string processName)
        {
            try
            {
                return Process.GetProcessesByName(processName).Length > 0;
            }
            catch
            {
                return false;
            }
        }

        private void Report(string text)
        {
            if (_report != null) _report(text);
        }
    }

    internal sealed class N8nSession : IDisposable
    {
        private readonly LauncherConfig _config;
        private readonly int _parentPid;
        private readonly string _sessionDir;
        private readonly string _stopFile;
        private readonly string _readyFile;
        private readonly string _stoppedFile;
        private readonly string _errorFile;
        private readonly string _heartbeatFile;
        private readonly Action<string> _report;
        private System.Threading.Timer _heartbeatTimer;
        private Process _worker;
        private DockerDesktopBackground _dockerDesktop;
        private int _stopRequested;
        private int _disposed;

        public N8nSession(LauncherConfig config, Action<string> report)
        {
            _config = config;
            _report = report;
            _parentPid = Process.GetCurrentProcess().Id;
            _sessionDir = Path.Combine(Log.DirectoryPath,
                "session-" + _parentPid + "-" + DateTime.Now.ToString("yyyyMMddHHmmss"));
            Directory.CreateDirectory(_sessionDir);

            _stopFile = Path.Combine(_sessionDir, "stop.flag");
            _readyFile = Path.Combine(_sessionDir, "ready.flag");
            _stoppedFile = Path.Combine(_sessionDir, "stopped.flag");
            _errorFile = Path.Combine(_sessionDir, "error.txt");
            _heartbeatFile = Path.Combine(_sessionDir, "heartbeat");

            WriteHeartbeat();
            _heartbeatTimer = new System.Threading.Timer(delegate { WriteHeartbeat(); }, null, 2000, 2000);
            Log.Write("创建启动会话：" + _sessionDir);
        }

        public string SessionDir
        {
            get { return _sessionDir; }
        }

        public bool Start(out string error)
        {
            error = null;
            try
            {
                _dockerDesktop = DockerDesktopBackground.Start(_config.DockerDesktop, Report);
                Report("正在请求管理员权限…");
                StartWorker();
                return WaitForReady(out error);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log.Write("启动管理员工作进程失败：" + ex);
                return false;
            }
        }

        private void StartWorker()
        {
            string arguments = "--elevated-worker --parent-pid " + _parentPid +
                               " --session-dir " + ProcessRunner.Quote(_sessionDir) +
                               " --log-file " + ProcessRunner.Quote(Log.FilePath);

            var info = new ProcessStartInfo(Application.ExecutablePath, arguments);
            info.UseShellExecute = true;
            info.Verb = "runas";
            info.WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory;
            info.WindowStyle = ProcessWindowStyle.Hidden;

            try
            {
                _worker = Process.Start(info);
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode == 1223)
                {
                    throw new Exception("已取消管理员授权，n8n 未启动。");
                }
                throw new Exception("无法以管理员身份启动（错误码 " + ex.NativeErrorCode + "）：" + ex.Message);
            }

            if (_worker == null)
            {
                throw new Exception("无法创建管理员工作进程。");
            }

            Log.Write("管理员工作进程已启动，PID=" + _worker.Id);
            Report("管理员权限已获取，正在启动 n8n…");
        }

        private bool WaitForReady(out string error)
        {
            error = null;
            var watch = Stopwatch.StartNew();
            int lastShown = -1;

            while (watch.Elapsed < TimeSpan.FromMinutes(15))
            {
                if (File.Exists(_readyFile)) return true;
                if (File.Exists(_errorFile))
                {
                    error = ReadError();
                    if (string.IsNullOrEmpty(error)) error = "管理员工作进程报告了错误，请查看日志：" + Log.FilePath;
                    return false;
                }
                if (WorkerExited())
                {
                    error = ReadError();
                    if (string.IsNullOrEmpty(error)) error = "管理员工作进程提前退出，未能启动 n8n。";
                    return false;
                }

                int seconds = (int)watch.Elapsed.TotalSeconds;
                if (seconds / 5 != lastShown)
                {
                    Report("正在启动 Docker 与 n8n…（已等待 " + seconds + " 秒）");
                    lastShown = seconds / 5;
                }
                Thread.Sleep(1000);
            }

            error = "等待 n8n 启动超时（15 分钟）。\n请查看日志：" + Log.FilePath;
            return false;
        }

        public bool Open(out IntPtr window, out string error)
        {
            bool ok = AppLauncher.OpenAndFind(_config, Report, out window, out error);
            StopDockerDesktopHider();
            return ok;
        }

        public void WaitForClose(IntPtr window)
        {
            while (WindowUtil.IsAlive(window))
            {
                if (Volatile.Read(ref _stopRequested) != 0) return;
                Thread.Sleep(1000);
            }
            Log.Write("n8n 应用窗口已关闭。");
        }

        public void SignalStop()
        {
            if (Interlocked.Exchange(ref _stopRequested, 1) != 0) return;
            try
            {
                File.WriteAllText(_stopFile, DateTime.Now.ToString("O"));
                Log.Write("已写入停止信号：" + _stopFile);
            }
            catch (Exception ex)
            {
                Log.Write("写入停止信号失败：" + ex.Message);
            }
        }

        public bool StopAndWait(out string error)
        {
            error = null;
            StopDockerDesktopHider();
            SignalStop();

            if (_worker == null) return true;

            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(180))
            {
                if (File.Exists(_stoppedFile)) return true;

                if (File.Exists(_errorFile))
                {
                    error = ReadError();
                    if (string.IsNullOrEmpty(error)) error = "管理员工作进程报告了错误，请查看日志：" + Log.FilePath;
                    return false;
                }

                if (WorkerExited())
                {
                    // 给工作进程一点时间把 stopped.flag 写完。
                    Thread.Sleep(300);
                    if (File.Exists(_stoppedFile)) return true;
                    error = ReadError();
                    if (string.IsNullOrEmpty(error)) error = "管理员工作进程已退出，但未确认容器停止成功。";
                    return false;
                }

                Thread.Sleep(500);
            }

            error = "等待停止 n8n 容器超时（3 分钟）。\n请查看日志：" + Log.FilePath;
            return false;
        }

        public void Abort()
        {
            SignalStop();
            try
            {
                if (_worker != null && !_worker.HasExited)
                {
                    _worker.WaitForExit(30000);
                }
            }
            catch
            {
            }
        }

        private bool WorkerExited()
        {
            try
            {
                return _worker != null && _worker.HasExited;
            }
            catch
            {
                return false;
            }
        }

        private string ReadError()
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    if (!File.Exists(_errorFile)) return null;
                    string text = File.ReadAllText(_errorFile, Encoding.UTF8).Trim();
                    if (!string.IsNullOrEmpty(text)) return text;
                }
                catch
                {
                }
                Thread.Sleep(100);
            }
            return File.Exists(_errorFile) ? "管理员工作进程报告了错误，但错误内容为空。请查看日志。" : null;
        }

        private void WriteHeartbeat()
        {
            try
            {
                File.WriteAllText(_heartbeatFile, DateTime.UtcNow.Ticks.ToString());
            }
            catch
            {
            }
        }

        private void Report(string text)
        {
            if (_report != null) _report(text);
        }

        private void StopDockerDesktopHider()
        {
            DockerDesktopBackground hider = Interlocked.Exchange(ref _dockerDesktop, null);
            if (hider != null) hider.Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            StopDockerDesktopHider();

            if (_heartbeatTimer != null)
            {
                _heartbeatTimer.Dispose();
                _heartbeatTimer = null;
            }

            bool workerExited = true;
            if (_worker != null)
            {
                try
                {
                    workerExited = _worker.HasExited;
                }
                catch
                {
                    workerExited = false;
                }
                try
                {
                    _worker.Dispose();
                }
                catch
                {
                }
            }

            try
            {
                if (File.Exists(_stoppedFile) || workerExited)
                {
                    Directory.Delete(_sessionDir, true);
                }
            }
            catch
            {
            }
        }
    }

    internal sealed class AppIcons : IDisposable
    {
        private Stream _stream;
        private Icon _baseIcon;

        public Icon FormIcon { get; private set; }
        public Icon TrayIcon { get; private set; }
        public Icon WindowIcon { get; private set; }
        public Icon LargeIcon { get; private set; }

        public static AppIcons Load()
        {
            var icons = new AppIcons();
            icons.Initialize();
            return icons;
        }

        private void Initialize()
        {
            _baseIcon = LoadBaseIcon();
            if (_baseIcon == null) _baseIcon = (Icon)SystemIcons.Application.Clone();

            FormIcon = CreateSizedIcon(32, 32);
            Size small = SystemInformation.SmallIconSize;
            if (small.Width <= 0 || small.Height <= 0) small = new Size(16, 16);
            TrayIcon = CreateSizedIcon(small.Width, small.Height);

            int bigSize = 32;
            try
            {
                using (Graphics graphics = Graphics.FromHwnd(IntPtr.Zero))
                {
                    bigSize = (int)Math.Round(32.0 * graphics.DpiX / 96.0);
                }
            }
            catch
            {
            }
            if (bigSize < 32) bigSize = 32;
            WindowIcon = CreateSizedIcon(bigSize, bigSize);
            LargeIcon = CreateSizedIcon(64, 64);
        }

        private Icon CreateSizedIcon(int width, int height)
        {
            try
            {
                return new Icon(_baseIcon, width, height);
            }
            catch
            {
                return (Icon)_baseIcon.Clone();
            }
        }

        private Icon LoadBaseIcon()
        {
            try
            {
                Assembly assembly = Assembly.GetExecutingAssembly();
                using (Stream stream = assembly.GetManifestResourceStream("N8nLauncher.n8n.ico"))
                {
                    if (stream != null)
                    {
                        var buffer = new byte[stream.Length];
                        int total = 0;
                        while (total < buffer.Length)
                        {
                            int read = stream.Read(buffer, total, buffer.Length - total);
                            if (read <= 0) break;
                            total += read;
                        }
                        _stream = new MemoryStream(buffer, 0, total, false, true);
                        Log.Write("已从内嵌资源加载 n8n.ico。");
                        return new Icon(_stream);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("加载内嵌 n8n.ico 失败：" + ex.Message);
            }

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDir, "n8n.ico"),
                Path.Combine(baseDir, "..", "n8n.ico")
            };
            foreach (string path in candidates)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        Log.Write("已加载外部 n8n.ico：" + Path.GetFullPath(path));
                        return new Icon(path);
                    }
                }
                catch
                {
                }
            }

            try
            {
                return Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch
            {
            }
            return null;
        }

        public void Dispose()
        {
            if (FormIcon != null)
            {
                FormIcon.Dispose();
                FormIcon = null;
            }
            if (TrayIcon != null)
            {
                TrayIcon.Dispose();
                TrayIcon = null;
            }
            if (WindowIcon != null)
            {
                WindowIcon.Dispose();
                WindowIcon = null;
            }
            if (LargeIcon != null)
            {
                LargeIcon.Dispose();
                LargeIcon = null;
            }
            if (_baseIcon != null)
            {
                _baseIcon.Dispose();
                _baseIcon = null;
            }
            if (_stream != null)
            {
                _stream.Dispose();
                _stream = null;
            }
        }
    }

    internal sealed class LauncherForm : Form
    {
        private readonly bool _noBrowser;
        private Label _statusLabel;
        private NotifyIcon _tray;
        private AppIcons _icons;
        private N8nSession _session;
        private bool _inTray;
        private int _finishing;
        private int _allowClose;

        public LauncherForm(bool noBrowser)
        {
            _noBrowser = noBrowser;

            Text = "n8n 一键启动";
            ClientSize = new Size(520, 225);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = false;
            ControlBox = false;
            ShowIcon = true;
            BackColor = Color.FromArgb(15, 17, 23);
            ForeColor = Color.White;
            AutoScaleMode = AutoScaleMode.Dpi;

            try
            {
                _icons = AppIcons.Load();
                Icon = _icons.FormIcon;
            }
            catch
            {
                try
                {
                    Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                }
                catch
                {
                }
            }

            var logo = new PictureBox();
            logo.Location = new Point(24, 24);
            logo.Size = new Size(56, 56);
            logo.SizeMode = PictureBoxSizeMode.Zoom;
            logo.BackColor = Color.Transparent;
            if (_icons != null) logo.Image = _icons.LargeIcon.ToBitmap();
            else if (Icon != null) logo.Image = Icon.ToBitmap();
            Controls.Add(logo);

            var title = new Label();
            title.Text = "n8n";
            title.Font = new Font("Microsoft YaHei UI", 18F, FontStyle.Bold);
            title.ForeColor = Color.White;
            title.BackColor = Color.Transparent;
            title.Location = new Point(96, 18);
            title.Size = new Size(390, 38);
            Controls.Add(title);

            var hint = new Label();
            hint.Text = "自动提权 · Docker 服务 · Edge 应用";
            hint.Font = new Font("Microsoft YaHei UI", 9F);
            hint.ForeColor = Color.FromArgb(140, 148, 165);
            hint.BackColor = Color.Transparent;
            hint.Location = new Point(98, 56);
            hint.Size = new Size(390, 20);
            Controls.Add(hint);

            _statusLabel = new Label();
            _statusLabel.Text = "正在准备启动…";
            _statusLabel.Font = new Font("Microsoft YaHei UI", 10F);
            _statusLabel.ForeColor = Color.FromArgb(225, 230, 240);
            _statusLabel.BackColor = Color.Transparent;
            _statusLabel.Location = new Point(24, 94);
            _statusLabel.Size = new Size(472, 48);
            Controls.Add(_statusLabel);

            var progress = new ProgressBar();
            progress.Location = new Point(24, 148);
            progress.Size = new Size(472, 14);
            progress.Style = ProgressBarStyle.Marquee;
            progress.MarqueeAnimationSpeed = 25;
            Controls.Add(progress);

            var footer = new Label();
            footer.Text = "启动后自动转入后台；关闭 n8n 应用时会停止对应的 Docker 容器。";
            footer.Font = new Font("Microsoft YaHei UI", 8.5F);
            footer.ForeColor = Color.FromArgb(115, 122, 138);
            footer.BackColor = Color.Transparent;
            footer.Location = new Point(24, 172);
            footer.Size = new Size(472, 20);
            Controls.Add(footer);

            var note = new Label();
            note.Text = "Docker Desktop 未运行时会自动后台启动；首次运行需要管理员授权。";
            note.Font = new Font("Microsoft YaHei UI", 8.5F);
            note.ForeColor = Color.FromArgb(95, 102, 118);
            note.BackColor = Color.Transparent;
            note.Location = new Point(24, 194);
            note.Size = new Size(472, 20);
            Controls.Add(note);

            _tray = new NotifyIcon();
            _tray.Icon = _icons != null ? _icons.TrayIcon : (Icon ?? SystemIcons.Application);
            _tray.Text = "n8n 启动器";
            _tray.Visible = false;

            var menu = new ContextMenuStrip();
            menu.Items.Add("显示状态", null, delegate { ShowFromTray(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("停止 n8n 并退出", null, delegate { StopFromTray(); });
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += delegate { ShowFromTray(); };
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            var thread = new Thread(RunFlow);
            thread.IsBackground = true;
            thread.Start();
        }

        private void RunFlow()
        {
            N8nSession session = null;
            try
            {
                var config = new LauncherConfig(AppDomain.CurrentDomain.BaseDirectory);
                session = new N8nSession(config, ReportStatus);
                _session = session;

                string error;
                if (!session.Start(out error))
                {
                    Fail(error);
                    return;
                }

                if (_noBrowser)
                {
                    BeginFinish();
                    return;
                }

                IntPtr window;
                if (!session.Open(out window, out error))
                {
                    Fail(error);
                    return;
                }

                ReportStatus("n8n 已打开，关闭应用后将自动停止容器。");
                BeginInvoke(new MethodInvoker(HideToTray));

                session.WaitForClose(window);
                BeginFinish();
            }
            catch (Exception ex)
            {
                Log.Write("启动流程异常：" + ex);
                Fail(ex.Message);
            }
        }

        private void Fail(string message)
        {
            if (_session != null) _session.SignalStop();
            try
            {
                BeginInvoke(new MethodInvoker(delegate
                {
                    ShowForm();
                    _tray.Visible = false;
                    MessageBox.Show(this,
                        (message ?? "未知错误") + "\n\n详细日志：\n" + Log.FilePath,
                        "n8n 启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    CloseSafely();
                }));
            }
            catch
            {
            }
        }

        private void BeginFinish()
        {
            if (Interlocked.Exchange(ref _finishing, 1) != 0) return;

            if (_session != null) _session.SignalStop();

            try
            {
                BeginInvoke(new MethodInvoker(delegate
                {
                    ShowForm();
                    _tray.Visible = false;
                    _statusLabel.Text = "正在停止 n8n 容器…";
                }));
            }
            catch
            {
            }

            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                bool ok = _session == null || _session.StopAndWait(out error);
                try
                {
                    BeginInvoke(new MethodInvoker(delegate
                    {
                        if (!ok)
                        {
                            MessageBox.Show(this,
                                (error ?? "停止容器失败") + "\n\n详细日志：\n" + Log.FilePath,
                                "n8n 停止失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        }
                        CloseSafely();
                    }));
                }
                catch
                {
                }
            });
        }

        private void HideToTray()
        {
            if (_inTray || _finishing != 0) return;
            _inTray = true;
            ShowInTaskbar = false;
            Hide();
            _tray.Visible = true;
            _tray.Text = "n8n 运行中 - 关闭应用后自动停止容器";
            try
            {
                _tray.ShowBalloonTip(3000, "n8n 已在后台运行",
                    "关闭 n8n 应用后，启动器会自动停止对应的 Docker 容器。", ToolTipIcon.Info);
            }
            catch
            {
            }
        }

        private void ShowFromTray()
        {
            ShowForm();
            if (_inTray)
            {
                _inTray = false;
                _tray.Visible = false;
            }
        }

        private void ShowForm()
        {
            ShowInTaskbar = true;
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        private void StopFromTray()
        {
            if (MessageBox.Show(this,
                "n8n 应用仍在运行。停止容器后，当前页面将无法继续使用。\n\n确定停止 n8n 并退出吗？",
                "停止 n8n", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                return;
            }

            if (_session != null) _session.SignalStop();
            BeginFinish();
        }

        private void ReportStatus(string text)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke(new MethodInvoker(delegate
                {
                    if (!IsDisposed && _statusLabel != null) _statusLabel.Text = text;
                }));
            }
            catch
            {
            }
        }

        private void CloseSafely()
        {
            Interlocked.Exchange(ref _allowClose, 1);
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_finishing != 0 && _allowClose == 0)
            {
                e.Cancel = true;
                return;
            }

            if (_allowClose == 0 && e.CloseReason != CloseReason.WindowsShutDown)
            {
                e.Cancel = true;
                if (MessageBox.Show(this,
                    "停止 n8n 容器并退出启动器吗？\n如果 n8n 应用仍开着，停止后页面将无法继续使用。",
                    "退出 n8n 启动器", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    if (_session != null) _session.SignalStop();
                    BeginFinish();
                }
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_tray != null)
                {
                    _tray.Visible = false;
                    _tray.Icon = null;
                    _tray.Dispose();
                    _tray = null;
                }
                if (_session != null)
                {
                    _session.Dispose();
                    _session = null;
                }
                if (_icons != null)
                {
                    Icon = null;
                    _icons.Dispose();
                    _icons = null;
                }
            }
            base.Dispose(disposing);
        }
    }

    internal static class SilentRunner
    {
        public static int Run(bool noBrowser)
        {
            var config = new LauncherConfig(AppDomain.CurrentDomain.BaseDirectory);
            using (var session = new N8nSession(config, delegate(string text)
            {
                Log.Write("[silent] " + text);
            }))
            {
                string error;
                if (!session.Start(out error))
                {
                    Log.Write("[silent] 启动失败：" + error);
                    return 1;
                }

                if (noBrowser)
                {
                    return session.StopAndWait(out error) ? 0 : 1;
                }

                IntPtr window;
                if (!session.Open(out window, out error))
                {
                    Log.Write("[silent] 打开应用失败：" + error);
                    session.SignalStop();
                    session.StopAndWait(out error);
                    return 1;
                }

                session.WaitForClose(window);
                if (!session.StopAndWait(out error))
                {
                    Log.Write("[silent] 停止失败：" + error);
                    return 1;
                }
                return 0;
            }
        }
    }
}






