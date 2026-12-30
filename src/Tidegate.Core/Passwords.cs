using System.Security.Cryptography;

namespace Tidegate.Core;

public static class Passwords
{
    const int Rounds = 600_000;
    public const int MinLength = 12;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return $"{Rounds}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(Derive(password, salt, Rounds))}";
    }
    public static bool Verify(string password, string stored)
    {
        var p = stored.Split('.');
        return CryptographicOperations.FixedTimeEquals(Derive(password, Convert.FromBase64String(p[1]), int.Parse(p[0])), Convert.FromBase64String(p[2]));
    }
    static byte[] Derive(string password, byte[] salt, int rounds) => Rfc2898DeriveBytes.Pbkdf2(password, salt, rounds, HashAlgorithmName.SHA256, 32);
}
