using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PhoneBox.Setup
{
    internal static class Program
    {
        private const string AppName = "PhoneBox";
        private const string AppVersion = "0.10.11";
        private const string UninstallRegPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PhoneBox";
        private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (args != null && args.Any(a => string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase)))
            {
                RunUninstallUi();
                return;
            }
            Application.Run(new InstallerForm());
        }

        private static void RunUninstallUi()
        {
            DialogResult answer = MessageBox.Show(
                "Uninstall PhoneBox from this computer?\n\nYour saved settings and phone pairings in %APPDATA%\\PhoneBox will be kept.",
                "Uninstall PhoneBox",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);
            if (answer != DialogResult.Yes) return;

            StopRunningAgent();
            string installDir = null;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(UninstallRegPath))
                {
                    if (key != null) installDir = key.GetValue("InstallLocation") as string;
                }
            }
            catch { }

            RemoveShortcuts();
            try
            {
                using (RegistryKey run = Registry.CurrentUser.OpenSubKey(RunRegPath, true))
                {
                    if (run != null) run.DeleteValue(AppName, false);
                }
            }
            catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallRegPath, false); } catch { }

            if (!string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir))
            {
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", string.Format("/c timeout /t 2 /nobreak >nul & rmdir /s /q \"{0}\"", installDir));
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                Process.Start(psi);
            }

            MessageBox.Show("PhoneBox has been uninstalled.", "Uninstall PhoneBox", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        internal static void StopRunningAgent()
        {
            foreach (Process p in Process.GetProcessesByName("PhoneBoxAgent"))
            {
                try
                {
                    p.Kill();
                    p.WaitForExit(3000);
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
            Thread.Sleep(400);
        }

        internal static void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string iconPath, string description)
        {
            string dir = Path.GetDirectoryName(shortcutPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            dynamic shell = Activator.CreateInstance(shellType);
            try
            {
                dynamic sc = shell.CreateShortcut(shortcutPath);
                sc.TargetPath = targetPath;
                sc.WorkingDirectory = workingDir;
                if (!string.IsNullOrEmpty(iconPath)) sc.IconLocation = iconPath;
                if (!string.IsNullOrEmpty(description)) sc.Description = description;
                sc.Save();
            }
            finally
            {
                Marshal.ReleaseComObject(shell);
            }
        }

        internal static void RemoveShortcuts()
        {
            string startMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "PhoneBox.lnk");
            string desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "PhoneBox.lnk");
            try { if (File.Exists(startMenu)) File.Delete(startMenu); } catch { }
            try { if (File.Exists(desktop)) File.Delete(desktop); } catch { }
        }

        internal static void RegisterInWindowsApps(string installDir, string exePath, string uninstallerPath)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallRegPath))
            {
                key.SetValue("DisplayName", AppName);
                key.SetValue("DisplayVersion", AppVersion);
                key.SetValue("Publisher", "PhoneBox");
                key.SetValue("InstallLocation", installDir);
                key.SetValue("DisplayIcon", exePath);
                key.SetValue("UninstallString", string.Format("\"{0}\" --uninstall", uninstallerPath));
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }

        internal static void SetAutoStart(bool enable, string exePath)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunRegPath))
            {
                if (enable) key.SetValue(AppName, string.Format("\"{0}\"", exePath));
                else key.DeleteValue(AppName, false);
            }
        }

        private sealed class InstallerForm : Form
        {
            private readonly TextBox _dirBox;
            private readonly CheckBox _chkStartup;
            private readonly CheckBox _chkStartMenu;
            private readonly CheckBox _chkDesktop;
            private readonly CheckBox _chkLaunch;
            private readonly ProgressBar _progress;
            private readonly Label _status;
            private readonly Button _installBtn;
            private readonly Button _browseBtn;

            public InstallerForm()
            {
                Text = "PhoneBox Setup";
                ClientSize = new Size(500, 360);
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MaximizeBox = false;
                StartPosition = FormStartPosition.CenterScreen;
                BackColor = Color.FromArgb(18, 22, 32);
                ForeColor = Color.FromArgb(238, 242, 255);
                Font = new Font("Segoe UI", 9.5f);

                using (Stream icoStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("phonebox.ico"))
                {
                    if (icoStream != null) Icon = new Icon(icoStream);
                }

                Label header = new Label();
                header.Text = string.Format("Install PhoneBox {0}", AppVersion);
                header.Font = new Font("Segoe UI", 16f, FontStyle.Bold);
                header.AutoSize = true;
                header.Location = new Point(24, 20);

                Label sub = new Label();
                sub.Text = "Includes Quick Controls bar, Windows PC Apps analyzer, Screen Recording & Antigravity hook.";
                sub.ForeColor = Color.FromArgb(156, 168, 194);
                sub.Location = new Point(24, 54);
                sub.Size = new Size(452, 36);

                Label dirLabel = new Label();
                dirLabel.Text = "Install folder:";
                dirLabel.AutoSize = true;
                dirLabel.Location = new Point(24, 100);

                _dirBox = new TextBox();
                _dirBox.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhoneBox");
                _dirBox.Location = new Point(24, 122);
                _dirBox.Size = new Size(364, 26);
                _dirBox.BackColor = Color.FromArgb(28, 34, 48);
                _dirBox.ForeColor = Color.White;
                _dirBox.BorderStyle = BorderStyle.FixedSingle;

                _browseBtn = new Button();
                _browseBtn.Text = "Browse...";
                _browseBtn.Location = new Point(396, 120);
                _browseBtn.Size = new Size(80, 28);
                _browseBtn.FlatStyle = FlatStyle.Flat;
                _browseBtn.BackColor = Color.FromArgb(38, 46, 64);
                _browseBtn.ForeColor = Color.White;
                _browseBtn.Click += (s, e) =>
                {
                    using (FolderBrowserDialog dlg = new FolderBrowserDialog())
                    {
                        dlg.SelectedPath = _dirBox.Text;
                        if (dlg.ShowDialog(this) == DialogResult.OK) _dirBox.Text = dlg.SelectedPath;
                    }
                };

                _chkStartup = new CheckBox();
                _chkStartup.Text = "Start PhoneBox automatically with Windows";
                _chkStartup.Checked = true;
                _chkStartup.AutoSize = true;
                _chkStartup.Location = new Point(24, 162);

                _chkStartMenu = new CheckBox();
                _chkStartMenu.Text = "Create Start Menu shortcut";
                _chkStartMenu.Checked = true;
                _chkStartMenu.AutoSize = true;
                _chkStartMenu.Location = new Point(24, 188);

                _chkDesktop = new CheckBox();
                _chkDesktop.Text = "Create Desktop shortcut";
                _chkDesktop.Checked = true;
                _chkDesktop.AutoSize = true;
                _chkDesktop.Location = new Point(24, 214);

                _chkLaunch = new CheckBox();
                _chkLaunch.Text = "Launch PhoneBox and open Settings after install";
                _chkLaunch.Checked = true;
                _chkLaunch.AutoSize = true;
                _chkLaunch.Location = new Point(24, 240);

                _progress = new ProgressBar();
                _progress.Location = new Point(24, 276);
                _progress.Size = new Size(452, 16);
                _progress.Style = ProgressBarStyle.Continuous;

                _status = new Label();
                _status.Text = "Ready to install. Existing settings and phone pairings are preserved.";
                _status.ForeColor = Color.FromArgb(148, 163, 184);
                _status.Location = new Point(24, 298);
                _status.Size = new Size(330, 38);

                _installBtn = new Button();
                _installBtn.Text = "Install";
                _installBtn.Location = new Point(366, 304);
                _installBtn.Size = new Size(110, 34);
                _installBtn.FlatStyle = FlatStyle.Flat;
                _installBtn.BackColor = Color.FromArgb(37, 99, 235);
                _installBtn.ForeColor = Color.White;
                _installBtn.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
                _installBtn.FlatAppearance.BorderSize = 0;
                _installBtn.Click += async (s, e) => await RunInstallAsync();

                Controls.AddRange(new Control[]
                {
                    header, sub, dirLabel, _dirBox, _browseBtn,
                    _chkStartup, _chkStartMenu, _chkDesktop, _chkLaunch,
                    _progress, _status, _installBtn
                });
            }

            private async Task RunInstallAsync()
            {
                string dest = _dirBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(dest))
                {
                    MessageBox.Show("Choose an install folder.");
                    return;
                }

                _installBtn.Enabled = false;
                _browseBtn.Enabled = false;
                _dirBox.Enabled = false;
                try
                {
                    _status.Text = "Stopping running PhoneBox agent...";
                    _progress.Value = 15;
                    await Task.Run(() => StopRunningAgent());

                    _status.Text = "Extracting PhoneBox files...";
                    _progress.Value = 40;
                    await Task.Run(() =>
                    {
                        if (File.Exists(dest)) File.Delete(dest);
                        Directory.CreateDirectory(dest);
                        using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
                        {
                            if (stream == null) throw new InvalidOperationException("Installer payload missing.");
                            using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Read))
                            {
                                string fullDest = Path.GetFullPath(dest);
                                if (!fullDest.EndsWith(Path.DirectorySeparatorChar.ToString()))
                                    fullDest += Path.DirectorySeparatorChar;
                                foreach (ZipArchiveEntry entry in archive.Entries)
                                {
                                    string target = Path.GetFullPath(Path.Combine(dest, entry.FullName));
                                    if (!target.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase)) continue;
                                    if (string.IsNullOrEmpty(entry.Name))
                                    {
                                        Directory.CreateDirectory(target);
                                    }
                                    else
                                    {
                                        string parent = Path.GetDirectoryName(target);
                                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                                        entry.ExtractToFile(target, true);
                                    }
                                }
                            }
                        }
                    });

                    string exePath = Path.Combine(dest, "PhoneBoxAgent.exe");
                    string uninstallerPath = Path.Combine(dest, "Uninstall.exe");

                    _status.Text = "Registering shortcuts and Windows Installed Apps...";
                    _progress.Value = 75;
                    bool startup = _chkStartup.Checked;
                    bool startMenu = _chkStartMenu.Checked;
                    bool desktop = _chkDesktop.Checked;

                    await Task.Run(() =>
                    {
                        string self = Assembly.GetExecutingAssembly().Location;
                        if (!string.IsNullOrEmpty(self) && File.Exists(self)
                            && !string.Equals(Path.GetFullPath(self), Path.GetFullPath(uninstallerPath), StringComparison.OrdinalIgnoreCase))
                        {
                            File.Copy(self, uninstallerPath, true);
                        }
                        RegisterInWindowsApps(dest, exePath, uninstallerPath);
                        SetAutoStart(startup, exePath);
                        if (startMenu)
                        {
                            string sm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "PhoneBox.lnk");
                            CreateShortcut(sm, exePath, dest, exePath, "PhoneBox Desktop Agent");
                        }
                        if (desktop)
                        {
                            string dk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "PhoneBox.lnk");
                            CreateShortcut(dk, exePath, dest, exePath, "PhoneBox Desktop Agent");
                        }
                    });

                    _progress.Value = 100;
                    _status.Text = "PhoneBox installed successfully!";

                    if (_chkLaunch.Checked && File.Exists(exePath))
                    {
                        ProcessStartInfo agentPsi = new ProcessStartInfo(exePath);
                        agentPsi.WorkingDirectory = dest;
                        agentPsi.UseShellExecute = true;
                        Process.Start(agentPsi);
                        await Task.Delay(1200);
                        ProcessStartInfo webPsi = new ProcessStartInfo("http://127.0.0.1:8765");
                        webPsi.UseShellExecute = true;
                        Process.Start(webPsi);
                    }

                    MessageBox.Show(string.Format("PhoneBox has been installed to:\n{0}", dest), "PhoneBox Setup Complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    Close();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(string.Format("Installation failed:\n{0}", ex.Message), "PhoneBox Setup Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    _installBtn.Enabled = true;
                    _browseBtn.Enabled = true;
                    _dirBox.Enabled = true;
                }
            }
        }
    }
}
