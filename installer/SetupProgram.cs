using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LocalLink.Installer;

internal static class SetupProgram
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new InstallerForm());
    }
}

sealed class InstallerForm : Form
{
    private readonly TextBox _dirBox;
    private readonly CheckBox _desktopChk;
    private readonly CheckBox _firewallChk;
    private readonly CheckBox _zeroTierChk;
    private readonly CheckBox _launchChk;
    private readonly ProgressBar _bar;
    private readonly Label _status;
    private readonly Button _installBtn;

    public InstallerForm()
    {
        Text = "LocalLink Setup (v1.6.1)";
        Size = new Size(520, 390);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(13, 17, 23);
        ForeColor = Color.FromArgb(241, 245, 249);

        try
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("locallink.ico");
            if (s != null) Icon = new Icon(s);
        }
        catch { }

        var title = new Label
        {
            Text = "LocalLink — Standalone Installer",
            Font = new Font("Segoe UI", 15, FontStyle.Bold),
            Location = new Point(24, 20),
            AutoSize = true
        };
        var sub = new Label
        {
            Text = "Universal Windows ↔ Android bridge (USB, Wi-Fi, Hotspot & ZeroTier VPN)",
            ForeColor = Color.FromArgb(16, 185, 129),
            Font = new Font("Segoe UI", 9),
            Location = new Point(24, 52),
            AutoSize = true
        };

        var dirLbl = new Label { Text = "Install Folder:", Location = new Point(24, 90), AutoSize = true };
        var defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "LocalLink");
        _dirBox = new TextBox
        {
            Text = defaultDir,
            Location = new Point(24, 112),
            Width = 375,
            BackColor = Color.FromArgb(22, 31, 46),
            ForeColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle
        };
        var browseBtn = new Button
        {
            Text = "Browse…",
            Location = new Point(408, 110),
            Width = 76,
            Height = 27,
            BackColor = Color.FromArgb(29, 40, 58),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        browseBtn.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { SelectedPath = _dirBox.Text };
            if (dlg.ShowDialog() == DialogResult.OK) _dirBox.Text = dlg.SelectedPath;
        };

        _desktopChk = new CheckBox { Text = "Create Desktop & Start Menu shortcuts", Checked = true, Location = new Point(24, 150), AutoSize = true };
        _firewallChk = new CheckBox { Text = "Allow Wi-Fi / Hotspot / ZeroTier in Windows Firewall (prompts UAC)", Checked = true, Location = new Point(24, 176), AutoSize = true };
        _zeroTierChk = new CheckBox { Text = "Install bundled ZeroTier One (for internet / VPN access, if missing)", Checked = true, Location = new Point(24, 202), AutoSize = true };
        _launchChk = new CheckBox { Text = "Launch LocalLink after installing", Checked = true, Location = new Point(24, 228), AutoSize = true };

        _bar = new ProgressBar { Location = new Point(24, 264), Width = 460, Height = 18 };
        _status = new Label { Text = "Ready to install.", Location = new Point(24, 288), Width = 340, ForeColor = Color.FromArgb(148, 163, 184) };

        _installBtn = new Button
        {
            Text = "Install",
            Location = new Point(374, 268),
            Width = 110,
            Height = 36,
            BackColor = Color.FromArgb(59, 130, 246),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 10, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat
        };
        _installBtn.FlatAppearance.BorderSize = 0;
        _installBtn.Click += async (_, _) => await RunInstallAsync();

        Controls.AddRange(new Control[] { title, sub, dirLbl, _dirBox, browseBtn, _desktopChk, _firewallChk, _launchChk, _bar, _status, _installBtn });
    }

    private async Task RunInstallAsync()
    {
        _installBtn.Enabled = false;
        var targetDir = _dirBox.Text.Trim();
        try
        {
            _status.Text = "Closing running LocalLink / ADB processes…";
            _bar.Style = ProgressBarStyle.Continuous;
            _bar.Value = 8;

            await Task.Run(() =>
            {
                // Cleanly stop any running LocalLink / scrcpy / adb inside targetDir so upgrade overwrites succeed
                var fullTarget = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                try
                {
                    var adbExe = Path.Combine(targetDir, "tools", "scrcpy", "adb.exe");
                    if (File.Exists(adbExe))
                    {
                        using var kill = Process.Start(new ProcessStartInfo
                        {
                            FileName = adbExe,
                            Arguments = "kill-server",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                        kill?.WaitForExit(3000);
                    }
                }
                catch { }

                foreach (var name in new[] { "LocalLink", "scrcpy", "adb" })
                {
                    foreach (var proc in Process.GetProcessesByName(name))
                    {
                        try
                        {
                            var pPath = proc.MainModule?.FileName;
                            if (pPath == null || pPath.StartsWith(fullTarget, StringComparison.OrdinalIgnoreCase) || name == "LocalLink")
                            {
                                proc.Kill(true);
                                proc.WaitForExit(3000);
                            }
                        }
                        catch { }
                    }
                }
            });

            _status.Text = "Extracting LocalLink files…";
            _bar.Value = 15;

            await Task.Run(() =>
            {
                Directory.CreateDirectory(targetDir);
                using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip")
                    ?? throw new InvalidOperationException("Embedded payload.zip missing");
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                int total = archive.Entries.Count;
                int done = 0;
                foreach (var entry in archive.Entries)
                {
                    var dest = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
                    if (!dest.StartsWith(Path.GetFullPath(targetDir), StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(dest); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    entry.ExtractToFile(dest, overwrite: true);
                    done++;
                    int pct = 15 + (int)(done * 65.0 / Math.Max(1, total));
                    Invoke(() => _bar.Value = Math.Min(80, pct));
                }
            });

            var exePath = Path.Combine(targetDir, "LocalLink.exe");

            if (_desktopChk.Checked)
            {
                _status.Text = "Creating shortcuts…";
                CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "LocalLink.lnk"), exePath, targetDir);
                var startDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "LocalLink");
                Directory.CreateDirectory(startDir);
                CreateShortcut(Path.Combine(startDir, "LocalLink.lnk"), exePath, targetDir);
            }
            _bar.Value = 88;

            // Register clean Add/Remove Programs entry (HKCU — no admin required!)
            RegisterUninstaller(targetDir, exePath);

            if (_firewallChk.Checked)
            {
                _status.Text = "Adding Private + ZeroTier firewall rules…";
                try
                {
                    var script =
                        "Remove-NetFirewallRule -DisplayName 'LocalLink TCP','LocalLink UDP Discovery','LocalLink UDP Remote','LocalLink ZeroTier TCP','LocalLink ZeroTier Remote' -ErrorAction SilentlyContinue; " +
                        "New-NetFirewallRule -DisplayName 'LocalLink TCP' -Direction Inbound -Protocol TCP -LocalPort 48765 -Action Allow -Profile Private; " +
                        "New-NetFirewallRule -DisplayName 'LocalLink UDP Discovery' -Direction Inbound -Protocol UDP -LocalPort 48766 -Action Allow -Profile Private; " +
                        "New-NetFirewallRule -DisplayName 'LocalLink UDP Remote' -Direction Inbound -Protocol UDP -LocalPort 48769 -Action Allow -Profile Private; " +
                        "New-NetFirewallRule -DisplayName 'LocalLink ZeroTier TCP' -Direction Inbound -Protocol TCP -LocalPort 48765 -Action Allow -InterfaceAlias 'ZeroTier*' -ErrorAction SilentlyContinue; " +
                        "New-NetFirewallRule -DisplayName 'LocalLink ZeroTier Remote' -Direction Inbound -Protocol UDP -LocalPort 48769 -Action Allow -InterfaceAlias 'ZeroTier*' -ErrorAction SilentlyContinue";
                    var p = Process.Start(new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = $"-NoProfile -Command \"{script}\"",
                        Verb = "runas",
                        UseShellExecute = true
                    });
                    p?.WaitForExit(15000);
                }
                catch { }
            }

            // Silently install bundled official ZeroTier One MSI if requested and not yet installed
            var ztMsi = Path.Combine(targetDir, "tools", "zerotier", "ZeroTierOne.msi");
            if (_zeroTierChk.Checked && File.Exists(ztMsi) && !File.Exists(@"C:\ProgramData\ZeroTier\One\zerotier-cli.bat"))
            {
                _status.Text = "Installing bundled ZeroTier One (VPN)…";
                try
                {
                    var zp = Process.Start(new ProcessStartInfo
                    {
                        FileName = "msiexec.exe",
                        Arguments = $"/i \"{ztMsi}\" /qn /norestart",
                        Verb = "runas",
                        UseShellExecute = true
                    });
                    zp?.WaitForExit(120000);
                }
                catch { }
            }

            _bar.Value = 100;
            _status.Text = "Installed successfully!";

            if (_launchChk.Checked && File.Exists(exePath))
                Process.Start(new ProcessStartInfo { FileName = exePath, WorkingDirectory = targetDir, UseShellExecute = true });

            MessageBox.Show("LocalLink installed successfully!\n\nFolder: " + targetDir + "\nPhone APK: " + Path.Combine(targetDir, "android", "build", "LocalLink.apk"),
                "LocalLink Setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show("Install failed: " + ex.Message, "LocalLink Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            _installBtn.Enabled = true;
            _status.Text = "Install failed.";
        }
    }

    private static void RegisterUninstaller(string targetDir, string exePath)
    {
        try
        {
            var uninstallBat = Path.Combine(targetDir, "Uninstall.cmd");
            File.WriteAllText(uninstallBat,
                "@echo off\r\n" +
                "taskkill /IM LocalLink.exe /F >nul 2>&1\r\n" +
                "reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\LocalLink\" /f >nul 2>&1\r\n" +
                "del \"%USERPROFILE%\\Desktop\\LocalLink.lnk\" >nul 2>&1\r\n" +
                "rmdir /s /q \"%APPDATA%\\Microsoft\\Windows\\Start Menu\\Programs\\LocalLink\" >nul 2>&1\r\n" +
                "start /b \"\" cmd /c \"timeout /t 2 >nul & rmdir /s /q \"" + targetDir + "\"\"\r\n");

            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\LocalLink");
            key.SetValue("DisplayName", "LocalLink (Zero-Telemetry Ecosystem)");
            key.SetValue("DisplayVersion", "1.6.1");
            key.SetValue("Publisher", "LocalLink");
            key.SetValue("InstallLocation", targetDir);
            key.SetValue("DisplayIcon", exePath);
            key.SetValue("UninstallString", $"\"{uninstallBat}\"");
            key.SetValue("NoModify", 1);
            key.SetValue("NoRepair", 1);
        }
        catch { }
    }

    private static void CreateShortcut(string lnkPath, string targetExe, string workDir)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            shortcut.TargetPath = targetExe;
            shortcut.WorkingDirectory = workDir;
            shortcut.IconLocation = targetExe;
            shortcut.Description = "LocalLink — Zero-Telemetry Phone ↔ Laptop Ecosystem";
            shortcut.Save();
        }
        catch { }
    }
}
