using System.Security.Cryptography;
using System.Text;

namespace NvrGateway.Core;

public sealed class ProtectedSecret : IDisposable
{
    private bool _disposed;

    internal ProtectedSecret(byte[] nonce, byte[] ciphertext, byte[] tag)
    {
        Nonce = nonce;
        Ciphertext = ciphertext;
        Tag = tag;
    }

    internal byte[] Nonce { get; }

    internal byte[] Ciphertext { get; }

    internal byte[] Tag { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CryptographicOperations.ZeroMemory(Nonce);
        CryptographicOperations.ZeroMemory(Ciphertext);
        CryptographicOperations.ZeroMemory(Tag);
        _disposed = true;
    }
}

public sealed class EphemeralSecretProtector : IDisposable
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private bool _disposed;

    public ProtectedSecret Protect(string value)
    {
        ThrowIfDisposed();

        var plaintext = Encoding.UTF8.GetBytes(value);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];

        try
        {
            using var aes = new AesGcm(_key);
            aes.Encrypt(nonce, plaintext, ciphertext, tag);
            return new ProtectedSecret(nonce, ciphertext, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public string Unprotect(ProtectedSecret secret)
    {
        ThrowIfDisposed();

        var plaintext = new byte[secret.Ciphertext.Length];

        try
        {
            using var aes = new AesGcm(_key);
            aes.Decrypt(secret.Nonce, secret.Ciphertext, secret.Tag, plaintext);
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CryptographicOperations.ZeroMemory(_key);
        _disposed = true;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(EphemeralSecretProtector));
        }
    }
}
