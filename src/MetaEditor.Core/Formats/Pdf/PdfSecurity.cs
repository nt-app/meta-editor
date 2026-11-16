using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MetaEditor.Core.Formats.Pdf;

internal sealed class PdfPasswordException(string message) : Exception(message);

internal sealed class PdfUnsupportedEncryptionException(string message) : Exception(message);

/// <summary>
/// The PDF standard security handler (RC4 40–128 bit, AES-128, AES-256), opened with the user password.
/// Most "protected" PDFs restrict printing or editing with an owner password but have an empty user password,
/// which is enough to read and write metadata.
/// </summary>
internal sealed class PdfSecurity
{
    private static readonly byte[] Padding =
    [
        0x28, 0xBF, 0x4E, 0x5E, 0x4E, 0x75, 0x8A, 0x41, 0x64, 0x00, 0x4E, 0x56, 0xFF, 0xFA, 0x01, 0x08,
        0x2E, 0x2E, 0x00, 0xB6, 0xD0, 0x68, 0x3E, 0x80, 0x2F, 0x0C, 0xA9, 0xFE, 0x64, 0x53, 0x69, 0x7A,
    ];

    private enum Cipher
    {
        None,
        Rc4,
        Aes128,
        Aes256,
    }

    private readonly byte[] _key;
    private readonly Cipher _stringCipher;
    private readonly Cipher _streamCipher;
    private readonly int _revision;

    private PdfSecurity(byte[] key, Cipher strings, Cipher streams, int revision, bool encryptMetadata, string description)
    {
        _key = key;
        _stringCipher = strings;
        _streamCipher = streams;
        _revision = revision;
        EncryptMetadata = encryptMetadata;
        Description = description;
    }

    public bool EncryptMetadata { get; }

    /// <summary>Human readable cipher description, e.g. "AES-256".</summary>
    public string Description { get; }

    public static PdfSecurity Open(PdfDictionary encrypt, byte[] id0, string password, Func<PdfObject?, PdfObject?> resolve)
    {
        var filter = (resolve(encrypt["Filter"]) as PdfName)?.Value;
        if (filter != "Standard")
            throw new PdfUnsupportedEncryptionException($"Security handler '{filter}' is not supported.");

        int Int(string key, int fallback) => resolve(encrypt[key]) is PdfInteger i ? (int)i.Value : fallback;
        byte[] Bytes(string key) => (resolve(encrypt[key]) as PdfString)?.Bytes ?? [];

        var v = Int("V", 0);
        var r = Int("R", 2);
        var lengthBits = Int("Length", 40);
        var p = Int("P", -1);
        var o = Bytes("O");
        var u = Bytes("U");
        var encryptMetadata = resolve(encrypt["EncryptMetadata"]) is not PdfBoolean { Value: false };

        Cipher strings, streams;
        switch (v)
        {
            case 1:
                strings = streams = Cipher.Rc4;
                lengthBits = 40;
                break;
            case 2:
                strings = streams = Cipher.Rc4;
                break;
            case 4 or 5:
                var cf = resolve(encrypt["CF"]) as PdfDictionary;
                strings = CryptFilter(cf, (resolve(encrypt["StrF"]) as PdfName)?.Value ?? "Identity", resolve, ref lengthBits);
                streams = CryptFilter(cf, (resolve(encrypt["StmF"]) as PdfName)?.Value ?? "Identity", resolve, ref lengthBits);
                break;
            default:
                throw new PdfUnsupportedEncryptionException($"Encryption version {v} is not supported.");
        }

        byte[] key;
        if (r >= 5)
        {
            key = OpenAes256(r, password, o, u, Bytes("OE"), Bytes("UE"));
        }
        else
        {
            var length = r == 2 ? 5 : Math.Clamp(lengthBits / 8, 5, 16);
            var pwd = Encoding.Latin1.GetBytes(password);
            key = ComputeKey(pwd, o, p, id0, r, length, encryptMetadata);
            if (!CheckUserKey(key, u, id0, r))
            {
                // The supplied password might be the owner password.
                var userPwd = RecoverUserPasswordFromOwner(pwd, o, r, length);
                key = ComputeKey(userPwd, o, p, id0, r, length, encryptMetadata);
                if (!CheckUserKey(key, u, id0, r))
                    throw new PdfPasswordException("The document requires a password to open.");
            }
        }

        var description = streams switch
        {
            Cipher.Aes256 => "AES-256",
            Cipher.Aes128 => "AES-128",
            Cipher.Rc4 => $"RC4 {key.Length * 8}-bit",
            _ => strings == Cipher.None ? "—" : "RC4",
        };
        return new PdfSecurity(key, strings, streams, r, encryptMetadata, description);
    }

    private static Cipher CryptFilter(PdfDictionary? cf, string name, Func<PdfObject?, PdfObject?> resolve, ref int lengthBits)
    {
        if (name == "Identity") return Cipher.None;
        if (resolve(cf?[name]) is not PdfDictionary filter) return Cipher.Rc4;
        var method = (resolve(filter["CFM"]) as PdfName)?.Value ?? "None";
        if (resolve(filter["Length"]) is PdfInteger len)
            lengthBits = len.Value <= 32 ? (int)len.Value * 8 : (int)len.Value;
        return method switch
        {
            "V2" => Cipher.Rc4,
            "AESV2" => Cipher.Aes128,
            "AESV3" => Cipher.Aes256,
            "None" => Cipher.None,
            _ => throw new PdfUnsupportedEncryptionException($"Crypt filter method '{method}' is not supported."),
        };
    }

    // ---- Revisions 2–4 (RC4 / AES-128) --------------------------------------------------------

    private static byte[] PadPassword(byte[] password)
    {
        var result = new byte[32];
        var n = Math.Min(32, password.Length);
        Array.Copy(password, result, n);
        Array.Copy(Padding, 0, result, n, 32 - n);
        return result;
    }

    private static byte[] ComputeKey(byte[] password, byte[] o, int p, byte[] id0, int r, int length, bool encryptMetadata)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(PadPassword(password));
        md5.AppendData(o.Length >= 32 ? o.AsSpan(0, 32) : o);
        Span<byte> pBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(pBytes, p);
        md5.AppendData(pBytes);
        md5.AppendData(id0);
        if (r >= 4 && !encryptMetadata) md5.AppendData([0xFF, 0xFF, 0xFF, 0xFF]);
        var hash = md5.GetHashAndReset();
        if (r >= 3)
        {
            for (var i = 0; i < 50; i++)
                hash = MD5.HashData(hash.AsSpan(0, length));
        }

        return hash.AsSpan(0, length).ToArray();
    }

    private static bool CheckUserKey(byte[] key, byte[] u, byte[] id0, int r)
    {
        if (u.Length < 16) return false;
        if (r == 2)
        {
            var expected = Rc4.Apply(key, Padding);
            return u.AsSpan(0, Math.Min(32, u.Length)).SequenceEqual(expected.AsSpan(0, Math.Min(32, u.Length)));
        }

        var hash = MD5.HashData([.. Padding, .. id0]);
        var x = Rc4.Apply(key, hash);
        var k = new byte[key.Length];
        for (var i = 1; i <= 19; i++)
        {
            for (var j = 0; j < key.Length; j++) k[j] = (byte)(key[j] ^ i);
            x = Rc4.Apply(k, x);
        }

        return u.AsSpan(0, 16).SequenceEqual(x.AsSpan(0, 16));
    }

    private static byte[] RecoverUserPasswordFromOwner(byte[] ownerPassword, byte[] o, int r, int length)
    {
        var hash = MD5.HashData(PadPassword(ownerPassword));
        if (r >= 3)
            for (var i = 0; i < 50; i++) hash = MD5.HashData(hash);
        var key = hash.AsSpan(0, length).ToArray();
        var data = o.AsSpan(0, Math.Min(32, o.Length)).ToArray();
        if (r == 2) return Rc4.Apply(key, data);
        var k = new byte[key.Length];
        for (var i = 19; i >= 0; i--)
        {
            for (var j = 0; j < key.Length; j++) k[j] = (byte)(key[j] ^ i);
            data = Rc4.Apply(k, data);
        }

        return data;
    }

    // ---- Revisions 5–6 (AES-256) -----------------------------------------------------------------

    private static byte[] OpenAes256(int r, string password, byte[] o, byte[] u, byte[] oe, byte[] ue)
    {
        if (u.Length < 48 || o.Length < 48) throw new InvalidDataException("Malformed AES-256 encryption dictionary.");
        var pwd = Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormKC));
        if (pwd.Length > 127) pwd = pwd[..127];

        // User password.
        if (Hash(r, pwd, u.AsSpan(32, 8), []).AsSpan().SequenceEqual(u.AsSpan(0, 32)))
        {
            var intermediate = Hash(r, pwd, u.AsSpan(40, 8), []);
            return AesNoPadding(intermediate, ue.AsSpan(0, 32).ToArray(), decrypt: true);
        }

        // Owner password.
        var uKey = u.AsSpan(0, 48).ToArray();
        if (Hash(r, pwd, o.AsSpan(32, 8), uKey).AsSpan().SequenceEqual(o.AsSpan(0, 32)))
        {
            var intermediate = Hash(r, pwd, o.AsSpan(40, 8), uKey);
            return AesNoPadding(intermediate, oe.AsSpan(0, 32).ToArray(), decrypt: true);
        }

        throw new PdfPasswordException("The document requires a password to open.");
    }

    private static byte[] AesNoPadding(byte[] key, byte[] data, bool decrypt)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var iv = new byte[16];
        return decrypt
            ? aes.DecryptCbc(data, iv, PaddingMode.None)
            : aes.EncryptCbc(data, iv, PaddingMode.None);
    }

    /// <summary>Algorithm 2.A / 2.B of ISO 32000-2.</summary>
    private static byte[] Hash(int r, byte[] password, ReadOnlySpan<byte> salt, byte[] userKey)
    {
        var k = SHA256.HashData([.. password, .. salt, .. userKey]);
        if (r == 5) return k;

        using var aes = Aes.Create();
        var round = 0;
        while (true)
        {
            var block = new byte[password.Length + k.Length + userKey.Length];
            password.CopyTo(block, 0);
            k.CopyTo(block, password.Length);
            userKey.CopyTo(block, password.Length + k.Length);
            var k1 = new byte[block.Length * 64];
            for (var i = 0; i < 64; i++) block.CopyTo(k1, i * block.Length);

            aes.Key = k.AsSpan(0, 16).ToArray();
            var e = aes.EncryptCbc(k1, k.AsSpan(16, 16), PaddingMode.None);

            var sum = 0;
            for (var i = 0; i < 16; i++) sum += e[i];
            k = (sum % 3) switch
            {
                0 => SHA256.HashData(e),
                1 => SHA384.HashData(e),
                _ => SHA512.HashData(e),
            };

            round++;
            if (round >= 64 && e[^1] <= round - 32) break;
        }

        return k.AsSpan(0, 32).ToArray();
    }

    // ---- Object encryption -----------------------------------------------------------------------

    private byte[] ObjectKey(int number, int generation, Cipher cipher)
    {
        if (cipher == Cipher.Aes256) return _key;
        var input = new byte[_key.Length + 5 + (cipher == Cipher.Aes128 ? 4 : 0)];
        _key.CopyTo(input, 0);
        input[_key.Length] = (byte)number;
        input[_key.Length + 1] = (byte)(number >> 8);
        input[_key.Length + 2] = (byte)(number >> 16);
        input[_key.Length + 3] = (byte)generation;
        input[_key.Length + 4] = (byte)(generation >> 8);
        if (cipher == Cipher.Aes128) "sAlT"u8.CopyTo(input.AsSpan(_key.Length + 5));
        var hash = MD5.HashData(input);
        return hash.AsSpan(0, Math.Min(_key.Length + 5, 16)).ToArray();
    }

    private byte[] Decrypt(Cipher cipher, int number, int generation, byte[] data)
    {
        if (cipher == Cipher.None || data.Length == 0) return data;
        var key = ObjectKey(number, generation, cipher);
        if (cipher == Cipher.Rc4) return Rc4.Apply(key, data);
        if (data.Length < 16) return [];
        using var aes = Aes.Create();
        aes.Key = key;
        var iv = data.AsSpan(0, 16);
        var body = data.AsSpan(16);
        if (body.Length == 0) return [];
        if (body.Length % 16 != 0) body = body[..(body.Length - body.Length % 16)];
        try
        {
            return aes.DecryptCbc(body, iv, PaddingMode.PKCS7);
        }
        catch (CryptographicException)
        {
            return aes.DecryptCbc(body, iv, PaddingMode.None);
        }
    }

    private byte[] Encrypt(Cipher cipher, int number, int generation, byte[] data)
    {
        if (cipher == Cipher.None) return data;
        var key = ObjectKey(number, generation, cipher);
        if (cipher == Cipher.Rc4) return Rc4.Apply(key, data);
        using var aes = Aes.Create();
        aes.Key = key;
        var iv = RandomNumberGenerator.GetBytes(16);
        return [.. iv, .. aes.EncryptCbc(data, iv, PaddingMode.PKCS7)];
    }

    public byte[] DecryptString(int number, int generation, byte[] data) => Decrypt(_stringCipher, number, generation, data);

    public byte[] EncryptString(int number, int generation, byte[] data) => Encrypt(_stringCipher, number, generation, data);

    public byte[] DecryptStream(int number, int generation, byte[] data) => Decrypt(_streamCipher, number, generation, data);

    public byte[] EncryptStream(int number, int generation, byte[] data) => Encrypt(_streamCipher, number, generation, data);

    /// <summary>Whether a stream with this dictionary is encrypted at all.</summary>
    public bool IsStreamEncrypted(PdfDictionary dict)
    {
        var type = dict.GetName("Type");
        if (type == "XRef") return false;
        if (type == "Metadata" && !EncryptMetadata) return false;
        // A stream-level Identity crypt filter disables encryption.
        if (dict["Filter"] is PdfName { Value: "Crypt" } || dict["Filter"] is PdfArray a && a.Items.FirstOrDefault() is PdfName { Value: "Crypt" })
        {
            var parms = dict["DecodeParms"] as PdfDictionary ?? (dict["DecodeParms"] as PdfArray)?.Items.FirstOrDefault() as PdfDictionary;
            if (parms?.GetName("Name") is null or "Identity") return false;
        }

        return true;
    }

    /// <summary>Encryptor used to serialise one indirect object of this document.</summary>
    public IObjectEncryptor ForObject(int number, int generation) => new ObjectEncryptor(this, number, generation);

    private sealed class ObjectEncryptor(PdfSecurity security, int number, int generation) : IObjectEncryptor
    {
        public byte[] EncryptString(byte[] plain) => security.EncryptString(number, generation, plain);

        public byte[]? EncryptStream(PdfStream stream)
        {
            if (stream.IsEncrypted) return stream.Data;
            return security.IsStreamEncrypted(stream.Dictionary) ? security.EncryptStream(number, generation, stream.Data) : stream.Data;
        }
    }
}

internal static class Rc4
{
    public static byte[] Apply(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        Span<byte> s = stackalloc byte[256];
        for (var i = 0; i < 256; i++) s[i] = (byte)i;
        for (int i = 0, j = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }

        var output = new byte[data.Length];
        for (int k = 0, i = 0, j = 0; k < data.Length; k++)
        {
            i = (i + 1) & 0xFF;
            j = (j + s[i]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
            output[k] = (byte)(data[k] ^ s[(s[i] + s[j]) & 0xFF]);
        }

        return output;
    }
}
