using System.Security.Cryptography;
using AlgoData.Models;
using Microsoft.AspNetCore.Identity;

namespace Dashboard.Auth;

public static class PasswordTools
{
    private static readonly PasswordHasher<UserEntity> Hasher = new();
    private static readonly string DummyHash = Hasher.HashPassword(new UserEntity(), "not-a-real-password-1A!");

    public static string Hash(string password) => Hasher.HashPassword(new UserEntity(), password);

    /// <summary>Always does the hashing work, even for an unknown user, so response time does not reveal which emails exist.</summary>
    public static bool Verify(UserEntity? user, string password)
    {
        var result = Hasher.VerifyHashedPassword(user ?? new UserEntity(), user?.PasswordHash ?? DummyHash, password);
        return user is not null && result != PasswordVerificationResult.Failed;
    }

    /// <summary>10 characters with at least one upper-case, lower-case, digit and symbol. Look-alike characters (0 O 1 l I) are left out.</summary>
    public static string Generate(int length = 10)
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ", lower = "abcdefghijkmnpqrstuvwxyz", digits = "23456789", symbols = "@#$%&*?!";
        var all = upper + lower + digits + symbols;
        var chars = new List<char>
        {
            upper[RandomNumberGenerator.GetInt32(upper.Length)], lower[RandomNumberGenerator.GetInt32(lower.Length)],
            digits[RandomNumberGenerator.GetInt32(digits.Length)], symbols[RandomNumberGenerator.GetInt32(symbols.Length)]
        };
        while (chars.Count < length) chars.Add(all[RandomNumberGenerator.GetInt32(all.Length)]);
        for (var i = chars.Count - 1; i > 0; i--)   // Fisher-Yates shuffle with the secure RNG
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars.ToArray());
    }

    /// <summary>Rule for passwords people choose themselves: 8+ characters, a letter and a digit.</summary>
    public static string? Validate(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 8) return "Password must be at least 8 characters.";
        if (!password.Any(char.IsLetter) || !password.Any(char.IsDigit)) return "Password must contain at least one letter and one digit.";
        return null;
    }

    /// <summary>Short fingerprint of the stored hash: when the password changes, old sessions stop working.</summary>
    public static string Stamp(string passwordHash) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(passwordHash)))[..16];
}