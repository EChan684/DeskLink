using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

internal static class Vault
{
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ReBotRemoteDesktop.Vault.v3");
    static string Dir { get { return Path.Combine(Path.GetDirectoryName(Profiles.FilePath), "vault"); } }
    static string CredPath(string id) { return Path.Combine(Dir, id + ".cred"); }

    internal static bool Has(string id)
    {
        return !string.IsNullOrEmpty(id) && File.Exists(CredPath(id));
    }

    internal static void Save(string id, string password)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(password)) return;
        Directory.CreateDirectory(Dir);
        byte[] plain = Encoding.UTF8.GetBytes(password);
        byte[] enc = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(CredPath(id), enc);
    }

    internal static string Load(string id)
    {
        try
        {
            string p = CredPath(id);
            if (!File.Exists(p)) return null;
            byte[] enc = File.ReadAllBytes(p);
            byte[] plain = ProtectedData.Unprotect(enc, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
    }

    internal static void Delete(string id)
    {
        try
        {
            string p = CredPath(id);
            if (File.Exists(p)) File.Delete(p);
        }
        catch { }
    }

    static readonly object askPassLock = new object();

    static bool IsAscii(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        for (int i = 0; i < s.Length; i++)
            if (s[i] > 127) return false;
        return true;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetShortPathName(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);

    static string TryShortPath(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path)) return null;
            var sb = new StringBuilder(Math.Max(260, path.Length + 64));
            uint n = GetShortPathName(path, sb, (uint)sb.Capacity);
            if (n > 0 && n < sb.Capacity) return sb.ToString();
            if (n >= sb.Capacity)
            {
                sb = new StringBuilder((int)n + 1);
                n = GetShortPathName(path, sb, (uint)sb.Capacity);
                if (n > 0 && n < sb.Capacity) return sb.ToString();
            }
        }
        catch { }
        return null;
    }

    static string[] PickAskPassPaths()
    {
        var list = new System.Collections.Generic.List<string>();
        string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ReBotRemoteDesktop", "askpass.exe");
        if (IsAscii(local)) list.Add(local);

        string tmpDir = Path.GetTempPath();
        string tmp = Path.Combine(tmpDir, "rebot-askpass.exe");
        if (IsAscii(tmp)) list.Add(tmp);

        string shortTmp = TryShortPath(tmpDir);
        if (!string.IsNullOrEmpty(shortTmp) && IsAscii(shortTmp))
        {
            string st = Path.Combine(shortTmp, "rebot-askpass.exe");
            if (!list.Contains(st)) list.Add(st);
        }

        string prog = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ReBotRemoteDesktop", "askpass.exe");
        if (IsAscii(prog) && !list.Contains(prog)) list.Add(prog);

        string baseDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "askpass.exe");
        if (IsAscii(baseDir) && !list.Contains(baseDir)) list.Add(baseDir);

        if (list.Count == 0) list.Add(local);
        return list.ToArray();
    }

    static bool BytesEqual(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    static bool TryWriteLauncher(string targetPath, byte[] content)
    {
        string dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(targetPath))
        {
            try
            {
                if (BytesEqual(File.ReadAllBytes(targetPath), content))
                    return true;
            }
            catch { }
        }

        string tmp = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, content);
            try
            {
                if (!File.Exists(targetPath))
                    File.Move(tmp, targetPath);
                else
                    File.Replace(tmp, targetPath, null);
                return true;
            }
            catch
            {
                File.Copy(tmp, targetPath, true);
                return true;
            }
        }
        catch
        {
            if (File.Exists(targetPath))
            {
                try
                {
                    if (BytesEqual(File.ReadAllBytes(targetPath), content))
                        return true;
                }
                catch { }
            }
            File.WriteAllBytes(targetPath, content);
            return true;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    internal static string EnsureAskPassLauncher()
    {
        byte[] content;
        using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("askpass.exe"))
        {
            if (s == null) throw new InvalidOperationException("缺少内置 SSH 身份认证组件 askpass.exe。");
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                content = ms.ToArray();
            }
        }

        try
        {
            string oldCmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ReBotRemoteDesktop", "askpass.cmd");
            if (File.Exists(oldCmd)) File.Delete(oldCmd);
        }
        catch { }

        Exception lastErr = null;
        lock (askPassLock)
        {
            foreach (string candidate in PickAskPassPaths())
            {
                try
                {
                    if (TryWriteLauncher(candidate, content))
                        return candidate;
                }
                catch (Exception ex)
                {
                    lastErr = ex;
                }
            }
        }
        if (lastErr != null) throw lastErr;
        throw new IOException("无法释放 SSH 身份认证组件 askpass.exe。");
    }

    internal static void AttachAskPass(ProcessStartInfo si, string machineId)
    {
        si.EnvironmentVariables["SSH_ASKPASS"] = EnsureAskPassLauncher();
        si.EnvironmentVariables["SSH_ASKPASS_REQUIRE"] = "force";
        si.EnvironmentVariables["DISPLAY"] = "dummy";
        si.EnvironmentVariables["REBOT_ASKPASS_ID"] = machineId;
        si.EnvironmentVariables["REBOT_VAULT_DIR_B64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(Dir));
    }

    internal static void EnsureLocalSshKey()
    {
        try
        {
            string sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
            string edPub = Path.Combine(sshDir, "id_ed25519.pub");
            string rsaPub = Path.Combine(sshDir, "id_rsa.pub");
            if (File.Exists(edPub) || File.Exists(rsaPub)) return;
            Directory.CreateDirectory(sshDir);
            string keygen = SshTools.Current.Keygen;
            if (!File.Exists(keygen)) return;
            string edPriv = Path.Combine(sshDir, "id_ed25519");
            var si = new ProcessStartInfo(keygen, "-t ed25519 -N \"\" -f \"" + edPriv + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var p = Process.Start(si))
            {
                p.WaitForExit(10000);
            }
        }
        catch { }
    }

    internal static string PromptPassword(Window owner, Machine m, string note)
    {
        string result = null;
        Action show = delegate
        {
            var dlg = new PasswordDialog(owner, m, note);
            if (dlg.ShowDialog() == true && !string.IsNullOrEmpty(dlg.Password))
            {
                Save(m.Id, dlg.Password);
                result = dlg.Password;
            }
        };
        if (owner != null && !owner.Dispatcher.CheckAccess())
            owner.Dispatcher.Invoke(show);
        else
            show();
        return result;
    }
}

public sealed class PasswordDialog : Window
{
    public string Password { get; private set; }
    readonly PasswordBox pwdBox;

    public PasswordDialog(Window owner, Machine m, string note)
    {
        Title = "SSH 身份认证 · " + m.Name + " - " + Brand.Name;
        Brand.ApplyToWindow(this);
        Owner = owner;
        Width = 440;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xF9, 0xFB));
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 15;
        Foreground = new SolidColorBrush(Color.FromRgb(0x19, 0x21, 0x2F));

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        root.Children.Add(new TextBlock { Text = "首次连接身份认证", FontSize = 20, FontWeight = FontWeights.SemiBold });
        root.Children.Add(new TextBlock { Text = m.Address + (m.Port > 0 ? ":" + m.Port : ""), FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(0x53, 0x63, 0x7A)), Margin = new Thickness(0, 4, 0, 14) });

        var card = new Border { Background = Brushes.White, CornerRadius = new CornerRadius(12), BorderBrush = new SolidColorBrush(Color.FromRgb(0xE1, 0xE5, 0xEB)), BorderThickness = new Thickness(1), Padding = new Thickness(16, 14, 16, 14) };
        var inner = new StackPanel();
        inner.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(note) ? "请输入远端 SSH 登录密码：" : note,
            FontSize = 14,
            Foreground = string.IsNullOrEmpty(note) ? new SolidColorBrush(Color.FromRgb(0x27, 0x33, 0x47)) : new SolidColorBrush(Color.FromRgb(0xC2, 0x41, 0x0C)),
            Margin = new Thickness(0, 0, 0, 8),
            TextWrapping = TextWrapping.Wrap
        });
        pwdBox = new PasswordBox
        {
            Height = 38,
            Padding = new Thickness(10, 0, 10, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            FontSize = 16,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xC6, 0xD0, 0xDE)),
            BorderThickness = new Thickness(1)
        };
        inner.Children.Add(pwdBox);
        inner.Children.Add(new TextBlock
        {
            Text = "凭据将经 Windows DPAPI 加密后仅保存在本机（不随导出配置迁移），同时自动部署 SSH 公钥实现后续免密连接。",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x5C, 0x6A, 0x7E)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0)
        });
        card.Child = inner;
        root.Children.Add(card);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var cancelBtn = new Button { Content = "取消", Height = 36, Padding = new Thickness(16, 0, 16, 0), Margin = new Thickness(0, 0, 10, 0), Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(0xD2, 0xDA, 0xE5)), BorderThickness = new Thickness(1), Cursor = Cursors.Hand };
        var okBtn = new Button { Content = "确认并记住", Height = 36, Padding = new Thickness(18, 0, 18, 0), Background = new SolidColorBrush(Color.FromRgb(0x06, 0x69, 0xD8)), Foreground = Brushes.White, BorderThickness = new Thickness(0), FontWeight = FontWeights.SemiBold, IsDefault = true, Cursor = Cursors.Hand };
        footer.Children.Add(cancelBtn);
        footer.Children.Add(okBtn);
        root.Children.Add(footer);

        Content = root;

        cancelBtn.Click += delegate { DialogResult = false; Close(); };
        okBtn.Click += delegate
        {
            if (string.IsNullOrEmpty(pwdBox.Password)) { pwdBox.Focus(); return; }
            Password = pwdBox.Password;
            DialogResult = true;
            Close();
        };
        PreviewKeyDown += (s, e) => { if (e.Key == Key.Escape) { DialogResult = false; Close(); } };
        Loaded += delegate { pwdBox.Focus(); };
    }
}
