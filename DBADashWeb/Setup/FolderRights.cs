using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DBADashWeb.Setup;

/// <summary>
/// Who can change the web app's program files.  Anyone who can could have the service run something else as its own account, or an administrator
/// run it the next time they start setup.  A folder made in C:\ can be changed by everyone who signs in to the computer.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class FolderRights
{
    private const FileSystemRights Change = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.DeleteSubdirectoriesAndFiles | GenericWrite | Replace;
    private const FileSystemRights Replace = FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | GenericAll;

    /// <summary>Rules for what is in a folder can have these, which .NET has no names for, rather than the rights they stand for</summary>
    private const FileSystemRights GenericAll = (FileSystemRights)0x10000000, GenericWrite = (FileSystemRights)0x40000000;

    private static readonly SecurityIdentifier CreatorOwner = new(WellKnownSidType.CreatorOwnerSid, null);
    private static readonly HashSet<SecurityIdentifier> Everyday = new[]
    {
        WellKnownSidType.BuiltinUsersSid, WellKnownSidType.AuthenticatedUserSid, WellKnownSidType.WorldSid, WellKnownSidType.InteractiveSid, WellKnownSidType.NetworkSid,
        WellKnownSidType.BuiltinGuestsSid, WellKnownSidType.AnonymousSid
    }.Select(t => new SecurityIdentifier(t, null)).ToHashSet();

    /// <summary>Groups that people are in without being chosen.  Domain Users is one in each domain.</summary>
    private static bool IsEveryday(SecurityIdentifier identity) => Everyday.Contains(identity) || (identity.IsAccountSid() && identity.Value.EndsWith("-513", StringComparison.Ordinal));

    /// <summary>Everyday users who can change what is in a folder</summary>
    public static IReadOnlyList<string> WritableBy(string folder) => Names(Rules(new DirectoryInfo(folder), true).Where(r => (r.FileSystemRights & Change) != 0));

    /// <summary>
    /// The folder, or one it is in, that everyday users can rename, whatever the rights inside it.  Null if there isn't one.  The drive isn't
    /// looked at, as it can't be renamed.
    /// </summary>
    public static ReplaceableFolder? Replaceable(string folder)
    {
        for (var directory = new DirectoryInfo(folder.TrimEnd('\\', '/')); directory?.Parent != null; directory = directory.Parent)
        {
            var allowed = Rules(directory, false).Where(r => (r.FileSystemRights & Replace) != 0)
                .Concat(Rules(directory.Parent, false).Where(r => (r.FileSystemRights & FileSystemRights.DeleteSubdirectoriesAndFiles) != 0));
            if (Names(allowed) is { Count: > 0 } names) return new ReplaceableFolder(directory.FullName, names);
        }
        return null;
    }

    /// <summary>Only lets everyday users read a folder and what is in it.  What others can do stays the same.</summary>
    /// <param name="owner">For everything in it, as the owner of a file can always change who can use it</param>
    public static void Protect(string folder, SecurityIdentifier owner)
    {
        var top = new DirectoryInfo(folder);
        if (top.Parent == null) throw new InvalidOperationException($"The web app is in {top.FullName}, not a folder of its own.  Move it to one, such as C:\\Program Files\\DBADashWeb, and run setup from there.");

        var security = top.GetAccessControl(AccessControlSections.Access);
        security.SetAccessRuleProtection(true, true); // Its own copy of what it inherits, so that it can be changed
        top.SetAccessControl(security);
        security = top.GetAccessControl(AccessControlSections.Access);
        Limit(security, new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        security.SetOwner(owner);
        top.SetAccessControl(security);

        // What is in it has the new rules by inheritance.  Any of its own are changed too.  Links aren't followed, as they can be to somewhere else.
        foreach (var item in top.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
        {
            if (item is DirectoryInfo directory)
            {
                var own = directory.GetAccessControl(AccessControlSections.Access);
                Limit(own);
                own.SetOwner(owner);
                directory.SetAccessControl(own);
            }
            else if (item is FileInfo file)
            {
                var own = file.GetAccessControl(AccessControlSections.Access);
                Limit(own);
                own.SetOwner(owner);
                file.SetAccessControl(own);
            }
        }
    }

    /// <param name="instead">For everyday users to have, if any had more</param>
    private static void Limit(FileSystemSecurity security, FileSystemAccessRule? instead = null)
    {
        var identities = security.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow && (r.FileSystemRights & Change) != 0).Select(r => (SecurityIdentifier)r.IdentityReference)
            .Where(i => IsEveryday(i) || i == CreatorOwner).Distinct().ToList();
        foreach (var identity in identities) security.PurgeAccessRules(identity);
        if (instead != null && identities.Count > 0) security.AddAccessRule(instead);
    }

    /// <param name="withInside">Also ones that are only for what is in the folder</param>
    private static IEnumerable<FileSystemAccessRule> Rules(DirectoryInfo directory, bool withInside) =>
        directory.GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow && IsEveryday((SecurityIdentifier)r.IdentityReference) && (withInside || !r.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)));

    private static List<string> Names(IEnumerable<FileSystemAccessRule> rules) => rules.Select(r => (SecurityIdentifier)r.IdentityReference).Distinct().Select(Name).ToList();

    private static string Name(SecurityIdentifier identity)
    {
        try
        {
            return identity.Translate(typeof(NTAccount)).Value;
        }
        catch (IdentityNotMappedException)
        {
            return identity.Value;
        }
    }
}
