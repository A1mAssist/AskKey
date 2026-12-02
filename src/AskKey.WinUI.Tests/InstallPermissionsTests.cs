using System.Security.AccessControl;
using System.Security.Principal;

namespace AskKeyApp.Tests;

public sealed class InstallPermissionsTests
{
    [Fact]
    public void MovedPrivatePayloadInheritsDestinationPermissions()
    {
        var root = Path.Combine(Path.GetTempPath(), "askkey-install-acl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var parent = new DirectoryInfo(root).GetAccessControl();
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            parent.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(root).SetAccessControl(parent);
            var staging = Directory.CreateDirectory(Path.Combine(root, "staging")).FullName;
            var privateAcl = new DirectorySecurity();
            privateAcl.SetAccessRuleProtection(true, false);
            privateAcl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
                FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(staging).SetAccessControl(privateAcl);
            Directory.CreateDirectory(Path.Combine(staging, "nested"));
            File.WriteAllText(Path.Combine(staging, "nested", "payload.txt"), "payload");
            var current = Path.Combine(root, "current");
            Directory.Move(staging, current);

            InstallPermissions.RestoreInheritance(current);

            var file = new FileInfo(Path.Combine(current, "nested", "payload.txt")).GetAccessControl();
            Assert.False(file.AreAccessRulesProtected);
            Assert.Contains(file.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
                rule => rule.IsInherited && rule.IdentityReference.Equals(system)
                    && (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl);
            Assert.Equal("payload", File.ReadAllText(Path.Combine(current, "nested", "payload.txt")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
