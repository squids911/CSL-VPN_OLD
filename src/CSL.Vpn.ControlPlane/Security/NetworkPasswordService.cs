using System.Security.Cryptography;

namespace CSL.Vpn.ControlPlane.Security;

/// <summary>PBKDF2 password verifier for the shared VPN network password.</summary>
public static class NetworkPasswordService
{
    private const int Iterations = 600_000;
    private const int SaltLength = 16;
    private const int HashLength = 32;

    public static (byte[] Salt, byte[] Hash) CreateVerifier(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltLength);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashLength);
        return (salt, hash);
    }

    public static bool Verify(string password, byte[] salt, byte[] expectedHash)
    {
        if (salt.Length != SaltLength || expectedHash.Length != HashLength)
            return false;

        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashLength);
        return CryptographicOperations.FixedTimeEquals(actual, expectedHash);
    }
}
