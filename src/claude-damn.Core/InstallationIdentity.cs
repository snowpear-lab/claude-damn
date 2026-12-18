using System.Reflection;
using System.Text.RegularExpressions;

namespace ClaudeDamn.Core;

// Older updaters require their original app hosts, scheduled tasks and per-user state.
// Bind the identity at publish time, never from a caller-supplied path or pipe request.
public static class InstallationIdentity
{
    public const string Product = "claude-damn";
    public static readonly string Id = typeof(InstallationIdentity).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .SingleOrDefault(item => item.Key == "OtaInstallId")?.Value ?? Product;

    public static string HelperFile => Id + ".Helper.exe";

    internal static string TagPrefix(string id)
    {
        if (id == Product) return Product;
        if (!Regex.IsMatch(id, @"\AClaudeDesktop[A-Za-z]+\z"))
            throw new InvalidOperationException("Invalid OTA installation identity.");
        return id["ClaudeDesktop".Length..].ToLowerInvariant();
    }
}
