using Microsoft.Extensions.FileProviders;

namespace Gateway.Api.Configuration;

/// <summary>
/// Configuration from secret files: one file per value, file name = configuration key,
/// file content = value. The same files come from <c>.secrets/gateway</c> under docker compose and
/// from Key Vault references in Azure Container Apps (ADR-0013, ADR-0014), so the app has no
/// dependency on where its secrets are stored.
/// </summary>
public static class MountedSecrets
{
    /// <summary>Where compose and Container Apps mount the secret files.</summary>
    public const string DefaultDirectory = "/run/secrets";

    /// <summary>
    /// Separator between configuration sections in a file name:
    /// <c>authentication--apikeys--pepper</c> is <c>Authentication:ApiKeys:Pepper</c>.
    /// Not the usual "__": Container Apps secret names allow only lowercase letters, digits and
    /// dashes, and each secret becomes a file of that name. "--" is also the convention for Key
    /// Vault secret names in .NET. Keys are case-insensitive, so lowercase names work everywhere.
    /// </summary>
    public const string SectionDelimiter = "--";

    /// <summary>
    /// Adds the secret files in <paramref name="directory"/>. Optional: outside containers the
    /// directory does not exist, and user secrets are used instead.
    /// </summary>
    public static IConfigurationBuilder AddMountedSecrets(
        this IConfigurationBuilder builder,
        string directory = DefaultDirectory)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.AddKeyPerFile(source =>
        {
            // Same as the framework's AddKeyPerFile(path, optional: true), which cannot set the
            // delimiter: a provider only if the directory exists, otherwise an empty source.
            // PhysicalFileProvider skips dot files, so the bookkeeping entries of a Kubernetes-style
            // secret volume ("..data") are not read as configuration.
            if (Directory.Exists(directory))
            {
                source.FileProvider = new PhysicalFileProvider(directory);
            }

            source.Optional = true;
            source.SectionDelimiter = SectionDelimiter;
        });
    }
}
