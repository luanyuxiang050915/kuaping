using System.Security.Cryptography;
using System.Text;

namespace Kvm.Core;

public static class Handshake
{
    public const byte ProtocolVersion = 1;
    public const int NonceSize = 16;
    public const int KeySize = 32;
    public const int ProofSize = 32;
    public const int PinLength = 6;
    public const int Pbkdf2Iterations = 100_000;

    public const string LabelAuth = "auth";
    public const string LabelOk = "ok";
    public const string LabelPair = "pair";

    public static byte[] RandomBytes(int count)
    {
        var b = new byte[count];
        RandomNumberGenerator.Fill(b);
        return b;
    }

    public static string GeneratePin() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    public static byte[] DeriveKeyFromPin(string pin, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeySize);

    /// <summary>HMAC-SHA256(key, label | a | b)。label 用 ASCII。</summary>
    public static byte[] ComputeProof(byte[] key, string label, byte[] a, byte[] b)
    {
        var labelBytes = Encoding.ASCII.GetBytes(label);
        var buf = new byte[labelBytes.Length + a.Length + b.Length];
        Buffer.BlockCopy(labelBytes, 0, buf, 0, labelBytes.Length);
        Buffer.BlockCopy(a, 0, buf, labelBytes.Length, a.Length);
        Buffer.BlockCopy(b, 0, buf, labelBytes.Length + a.Length, b.Length);
        return HMACSHA256.HashData(key, buf);
    }

    public static bool VerifyProof(byte[] key, string label, byte[] a, byte[] b, byte[] proof)
    {
        if (proof.Length != ProofSize) return false;
        return CryptographicOperations.FixedTimeEquals(ComputeProof(key, label, a, b), proof);
    }
}

public class KvmProtocolException : Exception
{
    public KvmProtocolException(string message) : base(message) { }
}

/// <summary>对端还没有配对密钥，需要用户输入配对码。</summary>
public sealed class PairingRequiredException : KvmProtocolException
{
    public PairingRequiredException() : base("需要配对码") { }
}

/// <summary>配对码错误或已过期。</summary>
public sealed class PairingFailedException : KvmProtocolException
{
    public PairingFailedException() : base("配对码错误或已过期") { }
}

/// <summary>台式机端在确认框里拒绝了本次配对请求（配对码本身可能仍然有效）。</summary>
public sealed class PairingRejectedException : KvmProtocolException
{
    public PairingRejectedException() : base("台式机拒绝了配对请求") { }
}

/// <summary>已配对但密钥不匹配（对方重置过配对）。</summary>
public sealed class AuthenticationFailedException : KvmProtocolException
{
    public AuthenticationFailedException() : base("认证失败，需要重新配对") { }
}
