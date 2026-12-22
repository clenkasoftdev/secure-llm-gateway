using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace Gateway.Core.Routing;

/// <summary>
/// Where a client's model name leads: which provider, and which model or deployment on that provider.
/// <see cref="Alias"/> is the name the client used (or <see cref="ModelCatalog.DefaultAlias"/>).
/// </summary>
public sealed record ModelRoute(string Alias, string Provider, string Model);

/// <summary>
/// The models clients may ask for (ADR-0017). Choosing a model is a cost and policy decision, so the
/// client picks from a configured list of public names instead of naming provider models directly.
/// </summary>
public interface IModelCatalog
{
    /// <summary>The public names clients may send, for error messages and documentation.</summary>
    IReadOnlyCollection<string> Aliases { get; }

    /// <summary>
    /// Resolves the client's model name; <see langword="null"/> means the default model.
    /// Returns <see langword="false"/> for a name that is not in the catalog.
    /// </summary>
    bool TryResolve(string? requestedModel, [NotNullWhen(true)] out ModelRoute? route);
}

/// <summary>
/// An immutable catalog built once at startup. Names are matched exactly (ordinal): a model name is an
/// identifier, and two spellings that both work would make usage and cost reports ambiguous.
/// </summary>
public sealed class ModelCatalog : IModelCatalog
{
    /// <summary>The alias used when a request names no model. Every catalog must contain it.</summary>
    public const string DefaultAlias = "default";

    private readonly FrozenDictionary<string, ModelRoute> _routes;

    /// <param name="provider">Name of the provider all routes lead to (one provider per deployment, ADR-0017).</param>
    /// <param name="models">Public alias → provider-side model or deployment name.</param>
    public ModelCatalog(string provider, IReadOnlyDictionary<string, string> models)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentNullException.ThrowIfNull(models);

        // The same rules as the options validator, enforced again here so the domain type cannot be
        // constructed in an invalid state, whoever builds it.
        if (!models.ContainsKey(DefaultAlias))
        {
            throw new ArgumentException($"The model catalog needs an entry named '{DefaultAlias}'.", nameof(models));
        }

        if (models.Any(m => string.IsNullOrWhiteSpace(m.Key) || string.IsNullOrWhiteSpace(m.Value)))
        {
            throw new ArgumentException("Model aliases and model names must not be empty.", nameof(models));
        }

        _routes = models.ToFrozenDictionary(
            m => m.Key,
            m => new ModelRoute(m.Key, provider, m.Value),
            StringComparer.Ordinal);
    }

    public IReadOnlyCollection<string> Aliases => _routes.Keys;

    public bool TryResolve(string? requestedModel, [NotNullWhen(true)] out ModelRoute? route) =>
        _routes.TryGetValue(requestedModel ?? DefaultAlias, out route);
}
