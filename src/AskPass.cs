using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

static class AskPass
{
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ReBotRemoteDesktop.Vault.v3");

    static bool IsSafeId(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        for (int i = 0; i < id.Length; i++)
        {
            char c = id[i];
            bool ok = (c >= '0' && c <= '9') ||
                      (c >= 'a' && c <= 'z') ||
                      (c >= 'A' && c <= 'Z') ||
                      c == '_' || c == '-';
            if (!ok) return false;
        }
        return true;
    }

    static void WriteUtf8Line(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text + "\n");
        Stream stdout = Console.OpenStandardOutput();
        stdout.Write(bytes, 0, bytes.Length);
        stdout.Flush();
    }

    static int Main(string[] args)
    {
        try
        {
            string prompt = args.Length > 0 ? string.Join(" ", args) : "";
            if (prompt.IndexOf("continue connecting", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                WriteUtf8Line("yes");
                return 0;
            }

            string id = Environment.GetEnvironmentVariable("REBOT_ASKPASS_ID");
            if (!IsSafeId(id)) return 1;

            string dir = null;
            string dirB64 = Environment.GetEnvironmentVariable("REBOT_VAULT_DIR_B64");
            if (!string.IsNullOrEmpty(dirB64))
                dir = Encoding.UTF8.GetString(Convert.FromBase64String(dirB64));
            if (string.IsNullOrEmpty(dir))
                dir = Environment.GetEnvironmentVariable("REBOT_VAULT_DIR");
            if (string.IsNullOrEmpty(dir)) return 1;

            string path = Path.Combine(dir, id + ".cred");
            if (!File.Exists(path)) return 1;

            byte[] enc = File.ReadAllBytes(path);
            byte[] plain = ProtectedData.Unprotect(enc, Entropy, DataProtectionScope.CurrentUser);
            WriteUtf8Line(Encoding.UTF8.GetString(plain));
            return 0;
        }
        catch
        {
            return 1;
        }
    }
}
