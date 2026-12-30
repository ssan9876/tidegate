using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Tidegate.Core;

namespace Tidegate.Server;

/// <summary>One administrator password and in-memory sign-in sessions.</summary>
public class Sessions(Store store, string dataDir)
{
    static readonly TimeSpan Idle = TimeSpan.FromHours(8);
    readonly ConcurrentDictionary<string, DateTime> _tokens = new();
    string InitialFile => Path.Combine(dataDir, "initial-password.txt");

    public bool MustChange => store.GetMeta("password.initial") == "1";

    public void EnsurePassword(ILogger log)
    {
        if (store.GetMeta("password") is not null) return;
        var password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(10));
        if (File.Exists(InitialFile)) File.Delete(InitialFile);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var w = new StreamWriter(InitialFile, options)) w.WriteLine(password);
        store.SetMeta("password.initial", "1");
        store.SetMeta("password", Passwords.Hash(password));
        log.LogWarning("First start: the administrator password is in {File}", InitialFile);
    }

    public string? SignIn(string password)
    {
        if (password.Length > 1024 || !Passwords.Verify(password, store.GetMeta("password")!)) return null;
        foreach (var (k, seen) in _tokens) if (DateTime.UtcNow - seen > Idle) _tokens.TryRemove(k, out _);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        _tokens[Key(token)] = DateTime.UtcNow;
        return token;
    }
    public bool Check(string? token)
    {
        if (string.IsNullOrEmpty(token) || !_tokens.TryGetValue(Key(token), out var seen) || DateTime.UtcNow - seen > Idle) return false;
        _tokens.TryUpdate(Key(token), DateTime.UtcNow, seen);
        return true;
    }
    public void SignOut(string? token) { if (token is not null) _tokens.TryRemove(Key(token), out _); }

    /// <summary>Changes the password and signs out every other session.</summary>
    public string? Change(string current, string next, string? token)
    {
        if (!Passwords.Verify(current, store.GetMeta("password")!)) return "The current password is wrong.";
        if (next.Length is < Passwords.MinLength or > 1024) return $"The new password needs at least {Passwords.MinLength} characters.";
        store.SetMeta("password", Passwords.Hash(next));
        store.SetMeta("password.initial", null);
        foreach (var k in _tokens.Keys) if (token is null || k != Key(token)) _tokens.TryRemove(k, out _);
        try { File.Delete(InitialFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return null;
    }
    static string Key(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
