using System.Runtime.InteropServices;
using System.Security.Principal;
using NetFwTypeLib;

namespace MinimalFirewall;

internal static class FirewallPackageScope
{
    internal static string Read(INetFwRule2 rule) =>
        (rule as INetFwRule3)?.LocalAppPackageId ?? string.Empty;

    internal static bool IsTagged(string? description) =>
        description?.StartsWith(MFWConstants.UwpDescriptionPrefix, StringComparison.Ordinal) == true;

    internal static bool IsUnscopedUwpRule(INetFwRule2 rule) =>
        IsTagged(rule.Description) && string.IsNullOrWhiteSpace(Read(rule));

    internal static void Apply(INetFwRule2 rule, string packageId, string? description, bool requirePackage = false)
    {
        if (string.IsNullOrWhiteSpace(packageId) && (requirePackage || IsTagged(description)))
        {
            string packageFamilyName = IsTagged(description)
                ? description![MFWConstants.UwpDescriptionPrefix.Length..]
                : string.Empty;
            packageId = DerivePackageId(packageFamilyName);
        }

        if (string.IsNullOrWhiteSpace(packageId))
        {
            return;
        }

        if (rule is not INetFwRule3 packageRule)
        {
            throw new InvalidOperationException("Windows Firewall does not support package-scoped rules.");
        }

        if (!string.Equals(packageRule.LocalAppPackageId, packageId, StringComparison.OrdinalIgnoreCase))
        {
            packageRule.LocalAppPackageId = packageId;
        }

        if (!string.Equals(packageRule.LocalAppPackageId, packageId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Windows Firewall did not retain the rule's package identity.");
        }
    }

    private static string DerivePackageId(string packageFamilyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageFamilyName);
        int result = DeriveAppContainerSidFromAppContainerName(packageFamilyName, out IntPtr sid);
        try
        {
            Marshal.ThrowExceptionForHR(result);
            return new SecurityIdentifier(sid).Value;
        }
        finally
        {
            if (sid != IntPtr.Zero)
            {
                FreeSid(sid);
            }
        }
    }

    [DllImport("userenv.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string appContainerName, out IntPtr sid);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern IntPtr FreeSid(IntPtr sid);
}
