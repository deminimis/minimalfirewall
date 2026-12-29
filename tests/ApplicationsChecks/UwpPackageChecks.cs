using System.Runtime.InteropServices;
using System.Text.Json;
using MinimalFirewall;
using NetFwTypeLib;

internal static class UwpPackageChecks
{
    public static void Run()
    {
        var ruleType = Type.GetTypeFromProgID("HNetCfg.FWRule", throwOnError: true)!;
        var first = (INetFwRule2)Activator.CreateInstance(ruleType)!;
        var second = (INetFwRule2)Activator.CreateInstance(ruleType)!;

        try
        {
            string calculator = MFWConstants.UwpDescriptionPrefix + "Microsoft.WindowsCalculator_8wekyb3d8bbwe";
            string photos = MFWConstants.UwpDescriptionPrefix + "Microsoft.Windows.Photos_8wekyb3d8bbwe";
            first.Description = calculator;
            Check(FirewallPackageScope.IsUnscopedUwpRule(first), "Recognize a legacy description-only UWP rule.");

            FirewallPackageScope.Apply(first, "", calculator, requirePackage: true);
            FirewallPackageScope.Apply(second, "", photos, requirePackage: true);
            string packageId = FirewallPackageScope.Read(first);
            Check(packageId.StartsWith("S-1-15-2-", StringComparison.Ordinal), "Store an AppContainer SID in the native rule.");
            Check(!FirewallPackageScope.IsUnscopedUwpRule(first), "The repaired rule must have a native package identity.");
            Check(packageId != FirewallPackageScope.Read(second), "Different packages must produce different native constraints.");
            var ruleModel = FirewallDataService.CreateAdvancedRuleViewModel(first);
            Check(ruleModel.LocalAppPackageId == packageId,
                "Reading a rule for editing or export must preserve its package constraint.");

            var exportType = ExportContainerJsonContext.Default.ExportContainer;
            string json = JsonSerializer.Serialize(new ExportContainer { AdvancedRules = [ruleModel] }, exportType);
            var restored = JsonSerializer.Deserialize(json, exportType)!.AdvancedRules!.Single()!;
            FirewallPackageScope.Apply(second, restored.LocalAppPackageId, description: null);
            Check(FirewallPackageScope.Read(second) == packageId, "Recreation must preserve a saved package constraint.");

            try
            {
                FirewallPackageScope.Apply(second, "", MFWConstants.UwpDescriptionPrefix, requirePackage: true);
                throw new InvalidOperationException("An empty package family name must fail instead of creating a broad rule.");
            }
            catch (ArgumentException)
            {
                Check(FirewallPackageScope.Read(second) == packageId, "A failed assignment must not clear the package scope.");
            }
        }
        finally
        {
            Marshal.ReleaseComObject(first);
            Marshal.ReleaseComObject(second);
        }

        Console.WriteLine("Native UWP package scope checks passed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
