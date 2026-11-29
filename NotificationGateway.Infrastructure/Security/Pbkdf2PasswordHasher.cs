using System.Security.Cryptography;
using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using NotificationGateway.Application.Abstractions;

namespace NotificationGateway.Infrastructure.Security;

public class Pbkdf2PasswordHasher : IPasswordHasher
{
    private const int CurrentIterations = 600_000;
    private const int LegacyIterations = 100_000;

    public string HashPassword(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(128 / 8);
        string hashed = Convert.ToBase64String(KeyDerivation.Pbkdf2(
            password: password,
            salt: salt,
            prf: KeyDerivationPrf.HMACSHA256,
            iterationCount: CurrentIterations,
            numBytesRequested: 256 / 8));

        return $"v2${CurrentIterations}${Convert.ToBase64String(salt)}${hashed}";
    }

    public bool VerifyPassword(string password, string passwordHash)
    {
        if (string.IsNullOrWhiteSpace(passwordHash)) return false;

        int iterations;
        byte[] salt;
        byte[] expectedHash;

        if (passwordHash.StartsWith("v2$", StringComparison.Ordinal))
        {
            var v2Parts = passwordHash.Split('$');
            if (v2Parts.Length != 4 || !int.TryParse(v2Parts[1], out iterations) || iterations < 10_000)
                return false;
            salt = Convert.FromBase64String(v2Parts[2]);
            expectedHash = Convert.FromBase64String(v2Parts[3]);
        }
        else
        {
            var parts = passwordHash.Split('.');
            if (parts.Length != 2) return false;
            iterations = LegacyIterations;
            salt = Convert.FromBase64String(parts[0]);
            expectedHash = Convert.FromBase64String(parts[1]);
        }

        byte[] checkHashed = KeyDerivation.Pbkdf2(
            password: password,
            salt: salt,
            prf: KeyDerivationPrf.HMACSHA256,
            iterationCount: iterations,
            numBytesRequested: 256 / 8);

        return CryptographicOperations.FixedTimeEquals(expectedHash, checkHashed);
    }
}
