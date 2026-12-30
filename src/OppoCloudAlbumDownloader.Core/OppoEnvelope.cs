using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace OppoCloudAlbumDownloader.Core.Services;

/// <summary>
/// 复现 OPPO 云相册前端公开 bundle 中的 V2 数字信封（OcloudEncrypt）与 ctoken 算法。
/// 仅用于访问用户本人账号的只读相册接口；无任何账号/令牌硬编码。
/// </summary>
public static class OppoEnvelope
{
    /// <summary>chunk-vendors-ext 中 OcloudEncrypt 配置 V2.rsaPublicKey（2048 位，公钥公开）。</summary>
    private const string V2PublicKeyBase64 =
        "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAu/gk/IJZwPFNknptbQ0P3Alw4xvKOxH3bb3khN01bD0QadkQhvi2TtiM92AnOxLiRXBZJ3G0ksbsX8L258p/WIh1CWjZxoboymypHt0wvdAoGgZsHaLU+8bik1zkN1WB1shReDTe8D8JgYgHcA+KTT4ZOecDo+5OiM816w3nJQmXpDkD85RkYG7kvfA9jCg9S1D6GTnCALTonLKXYqXlwoQb1qkHRzFidvfiXLKG2CrXMkwYKbaD9EWncYHOiaawjXDjEfh+/tgaq19owPPEgUgcY5VRMdmGCxZ64dfT9v+4sh1ifc+xHgR95Cezr3O1gSfBV22DJSIBXlLWCggpjwIDAQAB";

    private static readonly string KeyAlphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
    private static readonly string RequestIdAlphabet = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ-_";
    private static readonly RSA V2Rsa = CreateRsa();
    private static readonly object RsaGate = new();

    public static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static RSA CreateRsa()
    {
        var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(V2PublicKeyBase64), out _);
        return rsa;
    }

    /// <summary>DJB2 变体：h=5381; h += (h&lt;&lt;5) + code; 最后 &amp; 0x7fffffff。</summary>
    public static uint ComputeCToken(string? token)
    {
        uint h = 5381;
        if (token != null)
            foreach (var ch in token)
                h = unchecked(h + (h << 5) + ch);
        return h & 0x7FFFFFFF;
    }

    /// <summary>e1bd：21 个随机字节映射为 [0-9a-zA-Z_-]。</summary>
    public static string NewRequestId()
    {
        var sb = new StringBuilder(21);
        for (int i = 0; i < 21; i++) sb.Append(RequestIdAlphabet[RandomNumberGenerator.GetInt32(RequestIdAlphabet.Length)]);
        return sb.ToString();
    }

    /// <summary>genKeyIv(128)：16 个随机字符（V2 下不做 Base64 包装）。</summary>
    public static string NewKeyIv()
    {
        var sb = new StringBuilder(16);
        for (int i = 0; i < 16; i++) sb.Append(KeyAlphabet[RandomNumberGenerator.GetInt32(KeyAlphabet.Length)]);
        return sb.ToString();
    }

    /// <summary>加密请求：返回 "RSA(key).RSA(iv).AES-CTR(data)" 与本次 key/iv 字节。</summary>
    public static (string RequestData, byte[] Key, byte[] Iv) EncryptV2(string plaintext)
    {
        var keyText = NewKeyIv();
        var ivText = NewKeyIv();
        var key = Encoding.ASCII.GetBytes(keyText);
        var iv = Encoding.ASCII.GetBytes(ivText);
        var cipher = AesCtr(key, iv, Encoding.UTF8.GetBytes(plaintext));
        string rsaKey, rsaIv;
        lock (RsaGate)
        {
            rsaKey = Convert.ToBase64String(V2Rsa.Encrypt(key, RSAEncryptionPadding.Pkcs1));
            rsaIv = Convert.ToBase64String(V2Rsa.Encrypt(iv, RSAEncryptionPadding.Pkcs1));
        }
        return (rsaKey + "." + rsaIv + "." + Convert.ToBase64String(cipher), key, iv);
    }

    public static byte[] DecryptV2(string base64, byte[] key, byte[] iv)
    {
        var text = base64.Trim();
        return AesCtr(key, iv, Convert.FromBase64String(text));
    }

    /// <summary>AES-CTR（无填充，128 位大端计数器从 iv 开始）；与 CryptoJS mode CTR 一致。</summary>
    public static byte[] AesCtr(byte[] key, byte[] iv, byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var enc = aes.CreateEncryptor();
        var counter = (byte[])iv.Clone();
        var keystream = new byte[16];
        var output = new byte[data.Length];
        for (int offset = 0; offset < data.Length; offset += 16)
        {
            enc.TransformBlock(counter, 0, 16, keystream, 0);
            int n = Math.Min(16, data.Length - offset);
            for (int i = 0; i < n; i++) output[offset + i] = (byte)(data[offset + i] ^ keystream[i]);
            IncrementCounter(counter);
        }
        return output;
    }

    private static void IncrementCounter(byte[] counter)
    {
        for (int i = counter.Length - 1; i >= 0; i--)
        {
            if (++counter[i] != 0) break;
        }
    }
}
