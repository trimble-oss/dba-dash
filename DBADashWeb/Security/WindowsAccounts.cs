using DBADashWeb.Data;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;

namespace DBADashWeb.Security;

/// <summary>Looks up Windows users and groups by name</summary>
public static class WindowsAccounts
{
    /// <summary>The account with this name or SID, or null if there isn't one.  DOMAIN\Name, Name@domain or Name.</summary>
    /// <exception cref="Win32Exception">It couldn't be looked up, such as when no domain controller can be reached</exception>
    public static AccessMember? Find(string name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        name = name.Trim();
        if (name.Length is 0 or > 512) return null;
        if (name.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                name = new SecurityIdentifier(name).Translate(typeof(NTAccount)).Value;
            }
            catch (Exception ex) when (ex is ArgumentException or IdentityNotMappedException)
            {
                return null;
            }
        }
        return Lookup(name);
    }

    /// <summary>The account someone entered, or a reason they can put right</summary>
    public static async Task<AccessMember> FindEnteredAsync(string name)
    {
        try
        {
            return await Task.Run(() => Find(name)) ?? throw new AccessChangeException($"Windows doesn't have a group or user called {name}.  Enter it as DOMAIN\\Name.");
        }
        catch (Win32Exception ex)
        {
            throw new AccessChangeException($"Windows couldn't look up {name}: {ex.Message}");
        }
    }

    [SupportedOSPlatform("windows")]
    private static AccessMember? Lookup(string name)
    {
        var (sidSize, domainSize) = (0u, 0u);
        LookupAccountName(null, name, null, ref sidSize, null, ref domainSize, out _);
        if (sidSize == 0) return NotFound();
        var sid = new byte[sidSize];
        var domain = new char[domainSize];
        if (!LookupAccountName(null, name, sid, ref sidSize, domain, ref domainSize, out var use)) return NotFound();
        if (use is not (User or Group or Alias or WellKnownGroup)) return null; // A domain or a computer, say
        var identifier = new SecurityIdentifier(sid, 0);
        // As Windows writes it, whatever way it was typed
        return new AccessMember(identifier.Value, identifier.Translate(typeof(NTAccount)).Value, use != User);

        static AccessMember? NotFound() => Marshal.GetLastWin32Error() is var error and not (NoneMapped or InvalidAccountName) ? throw new Win32Exception(error) : null;
    }

    /// <summary>
    /// The groups a user is in, as they would be if they signed in.  Windows only says for people in a domain, so null if it won't.
    /// </summary>
    public static Person? SignInOf(AccessMember user, DateTimeOffset now)
    {
        if (!OperatingSystem.IsWindows() || user.Name.Split('\\') is not [var domain, var account]) return null;
        try
        {
            using var identity = new WindowsIdentity($"{account}@{domain}");
            // Asked for by name, so make sure it is the same person
            return identity.User?.Value == user.Id ? Person.FromWindows(identity, now) : null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or OutOfMemoryException)
        {
            return null;
        }
    }

    private const int User = 1, Group = 2, Alias = 4, WellKnownGroup = 5;
    private const int NoneMapped = 1332, InvalidAccountName = 1315;

    [DllImport("advapi32.dll", EntryPoint = "LookupAccountNameW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupAccountName(string? systemName, string accountName, [Out] byte[]? sid, ref uint sidSize, [Out] char[]? domainName, ref uint domainSize, out int use);
}
