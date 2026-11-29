using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace TrollWrangler;

/// <summary>
/// 配置文件里所有密钥的封存层。
///
/// 为什么不用「哈希」：API Key 必须原样发给上游才能用，哈希之后就再也拿不回来了，
/// 所以密钥不可能做成不可逆。能做的极限是「存下来的这堆字节，离开这台机器这个人就打不开」：
///
///   - Windows：DPAPI（CryptProtectData，当前用户作用域）。密文由操作系统用登录凭据派生出的
///     主密钥保护，写到别的电脑、别的 Windows 账户下解不开；程序本身不持有任何固定密钥，
///     所以也没有「把 exe 里的 key 抠出来就能解」这条路。
///   - 其他平台：本机密钥文件（0600）+ AES-256-GCM。等价强度略低（密钥就在旁边），
///     但至少磁盘上的配置不是明文；桌面客户端只跑 Windows，这条路实际用不到。
///
/// 密文带前缀，读到不带前缀的值＝老版本的明文配置，交给上层做一次迁移封存。
/// </summary>
public static class SecretBox
{
    private const string PrefixDpapi = "enc1:";
    private const string PrefixAes = "enc2:";

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("deepsleep.config.v1");

    /// <summary>非 Windows 分支的密钥文件目录（初始化成配置所在目录）。</summary>
    private static string _keyDir = "";

    public static void Configure(string dataDir)
    {
        if (!string.IsNullOrWhiteSpace(dataDir)) _keyDir = dataDir;
    }

    public static bool IsSealed(string? s) =>
        !string.IsNullOrEmpty(s) &&
        (s.StartsWith(PrefixDpapi, StringComparison.Ordinal) || s.StartsWith(PrefixAes, StringComparison.Ordinal));

    /// <summary>加密一个明文。空串原样返回（没必要给空值套一层）。</summary>
    public static string Seal(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        byte[] raw = Encoding.UTF8.GetBytes(plain);
        try
        {
            // 用运行期判断，不能靠 #if WINDOWS：同一个 data 目录会被两个宿主打开
            //（WPF 壳是 net10.0-windows，命令行宿主是 net10.0），两边的加密方式必须一致，
            // 否则一边写的配置另一边解不开。
            if (OperatingSystem.IsWindows())
                return PrefixDpapi + Convert.ToBase64String(DpapiProtect(raw));
            return PrefixAes + Convert.ToBase64String(AesSeal(raw));
        }
        catch
        {
            // 加密失败宁可报错也不落明文：抛出去，让调用方把这次保存整体放弃。
            throw;
        }
    }

    /// <summary>解开一个已封存的值。不是密文就原样返回。</summary>
    public static bool TryOpen(string stored, out string plain)
    {
        plain = "";
        if (string.IsNullOrEmpty(stored)) return true;

        if (!IsSealed(stored)) { plain = stored; return true; }

        try
        {
            byte[] blob = Convert.FromBase64String(stored[(PrefixDpapi.Length)..]);
            if (stored.StartsWith(PrefixDpapi, StringComparison.Ordinal))
            {
                // 不是 Windows 就没有 DPAPI 可调：这份配置是从 Windows 带过来的，解不开
                if (!OperatingSystem.IsWindows()) return false;
                plain = Encoding.UTF8.GetString(DpapiUnprotect(blob));
                return true;
            }
            plain = Encoding.UTF8.GetString(AesOpen(blob));
            return true;
        }
        catch
        {
            return false;
        }
    }

    // -------------------------------------------------- 云端同步用的密钥 ----

    /// <summary>同步用的附加认证数据：把密文绑死在「同步 Key」这个用途上。</summary>
    private static readonly byte[] SyncAad = Encoding.UTF8.GetBytes("deepsleep.sync.keys.v1");

    /// <summary>
    /// 用账号密码派生同步密钥（PBKDF2-SHA256，21 万次）。
    ///
    /// 盐是每次同步都随密文一起上传的公开值，密码本身不上传 —— 服务器只有盐和密文，
    /// 推不出这把密钥，也就解不开里面存的 API Key。
    /// </summary>
    public static byte[] DeriveSyncKey(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, 210_000,
            HashAlgorithmName.SHA256, 32);

    /// <summary>用派生密钥封装一段明文（AES-256-GCM）。返回 base64(nonce|tag|密文)。</summary>
    public static string SealWithKey(byte[] key, string plain)
    {
        byte[] raw = Encoding.UTF8.GetBytes(plain);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] tag = new byte[16];
        byte[] ct = new byte[raw.Length];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, raw, ct, tag, SyncAad);

        var buf = new byte[nonce.Length + tag.Length + ct.Length];
        Buffer.BlockCopy(nonce, 0, buf, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, buf, nonce.Length, tag.Length);
        Buffer.BlockCopy(ct, 0, buf, nonce.Length + tag.Length, ct.Length);
        return Convert.ToBase64String(buf);
    }

    public static bool TryOpenWithKey(byte[] key, string blob, out string plain)
    {
        plain = "";
        try
        {
            byte[] buf = Convert.FromBase64String(blob);
            if (buf.Length < 28) return false;
            byte[] nonce = buf[..12], tag = buf[12..28], ct = buf[28..];
            byte[] raw = new byte[ct.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, ct, tag, raw, SyncAad);
            plain = Encoding.UTF8.GetString(raw);
            return true;
        }
        catch { return false; }
    }

    // ------------------------------------------------------------ Windows ----
    // 这段在非 Windows 上不会被调用（上面用 OperatingSystem.IsWindows() 挡住了），
    // 但必须编译进去 —— 同一份库要同时供 net10.0-windows 和 net10.0 两个目标使用。

    private const int CryptprotectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob pDataIn, string? szDataDescr,
        ref Blob pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out Blob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob pDataIn, IntPtr ppszDataDescr,
        ref Blob pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out Blob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[] DpapiProtect(byte[] data)
    {
        IntPtr pIn = IntPtr.Zero, pEnt = IntPtr.Zero;
        Blob outBlob = default;
        try
        {
            pIn = Marshal.AllocHGlobal(data.Length);
            Marshal.Copy(data, 0, pIn, data.Length);
            pEnt = Marshal.AllocHGlobal(Entropy.Length);
            Marshal.Copy(Entropy, 0, pEnt, Entropy.Length);

            var inBlob = new Blob { cbData = data.Length, pbData = pIn };
            var entBlob = new Blob { cbData = Entropy.Length, pbData = pEnt };

            if (!CryptProtectData(ref inBlob, "deepsleep", ref entBlob, IntPtr.Zero, IntPtr.Zero,
                    CryptprotectUiForbidden, out outBlob))
                throw new CryptographicException("CryptProtectData 失败：" + Marshal.GetLastWin32Error());

            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            if (pIn != IntPtr.Zero) Marshal.FreeHGlobal(pIn);
            if (pEnt != IntPtr.Zero) Marshal.FreeHGlobal(pEnt);
        }
    }

    private static byte[] DpapiUnprotect(byte[] data)
    {
        IntPtr pIn = IntPtr.Zero, pEnt = IntPtr.Zero;
        Blob outBlob = default;
        try
        {
            pIn = Marshal.AllocHGlobal(data.Length);
            Marshal.Copy(data, 0, pIn, data.Length);
            pEnt = Marshal.AllocHGlobal(Entropy.Length);
            Marshal.Copy(Entropy, 0, pEnt, Entropy.Length);

            var inBlob = new Blob { cbData = data.Length, pbData = pIn };
            var entBlob = new Blob { cbData = Entropy.Length, pbData = pEnt };

            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero,
                    CryptprotectUiForbidden, out outBlob))
                throw new CryptographicException("CryptUnprotectData 失败：" + Marshal.GetLastWin32Error());

            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            if (pIn != IntPtr.Zero) Marshal.FreeHGlobal(pIn);
            if (pEnt != IntPtr.Zero) Marshal.FreeHGlobal(pEnt);
        }
    }

    // ------------------------------------------------------- 非 Windows ----

    /// <summary>本机密钥文件：第一次用的时候生成 32 字节，权限 0600。</summary>
    private static byte[] AesKey()
    {
        string dir = _keyDir.Length > 0 ? _keyDir : AppContext.BaseDirectory;
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, ".vaultkey");

        if (File.Exists(path))
        {
            byte[] exist = File.ReadAllBytes(path);
            if (exist.Length == 32) return exist;
        }

        byte[] key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(path, key);
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch { }
        return key;
    }

    private static byte[] AesSeal(byte[] plain)
    {
        byte[] key = AesKey();
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] tag = new byte[16];
        byte[] ct = new byte[plain.Length];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plain, ct, tag, Entropy);

        var outBuf = new byte[nonce.Length + tag.Length + ct.Length];
        Buffer.BlockCopy(nonce, 0, outBuf, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, outBuf, nonce.Length, tag.Length);
        Buffer.BlockCopy(ct, 0, outBuf, nonce.Length + tag.Length, ct.Length);
        return outBuf;
    }

    private static byte[] AesOpen(byte[] blob)
    {
        if (blob.Length < 28) throw new CryptographicException("密文太短");
        byte[] key = AesKey();
        byte[] nonce = blob[..12];
        byte[] tag = blob[12..28];
        byte[] ct = blob[28..];
        byte[] plain = new byte[ct.Length];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, ct, tag, plain, Entropy);
        return plain;
    }
}
