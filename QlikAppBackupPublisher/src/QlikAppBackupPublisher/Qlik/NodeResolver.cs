using QlikAppBackupPublisher.Configuration;
using QlikAppBackupPublisher.Models;
using Serilog;

namespace QlikAppBackupPublisher.Qlik;

/// <summary>
/// Export (Work) ve publish (Stream) node'larını QMC node tag'lerine göre bulur.
/// Kaynak: central node'da GET /qrs/servernodeconfiguration/full.
/// </summary>
public static class NodeResolver
{
    public static async Task<ResolvedNodes> ResolveAsync(QrsClient central, NodeSettings settings, CancellationToken ct)
    {
        IReadOnlyList<QrsServerNode>? nodes = null;
        if (string.IsNullOrWhiteSpace(settings.ExportHostOverride) || string.IsNullOrWhiteSpace(settings.PublishHostOverride))
        {
            nodes = await central.GetServerNodesAsync(ct);
            Log.Information("Qlik node'ları: {Nodes}",
                string.Join(" | ", nodes.Select(n => $"{n.Name} ({n.HostName}) tags=[{string.Join(",", n.Tags.Select(t => t.Name))}]")));
        }

        var (exportHost, exportSource) = Pick(nodes, settings.ExportNodeTag, settings.ExportHostOverride, settings.WhenMultipleNodes, "Export");
        var (publishHost, publishSource) = Pick(nodes, settings.PublishNodeTag, settings.PublishHostOverride, settings.WhenMultipleNodes, "Publish");

        Log.Information("Export node: {Host} ({Source}); Publish node: {PubHost} ({PubSource})", exportHost, exportSource, publishHost, publishSource);
        return new ResolvedNodes(exportHost, exportSource, publishHost, publishSource);
    }

    /// <summary>Saf seçim mantığı (test edilebilir).</summary>
    internal static (string Host, string Source) Pick(IReadOnlyList<QrsServerNode>? nodes, string? tag, string? hostOverride,
        MultipleNodeMode mode, string purpose)
    {
        if (!string.IsNullOrWhiteSpace(hostOverride))
            return (hostOverride.Trim(), "override");

        if (string.IsNullOrWhiteSpace(tag))
            throw new InvalidOperationException($"{purpose} node için tag veya override verilmeli.");
        if (nodes is null)
            throw new InvalidOperationException("Node listesi alınamadı.");

        var matches = nodes
            .Where(n => n.Tags.Any(t => string.Equals(t.Name?.Trim(), tag.Trim(), StringComparison.OrdinalIgnoreCase)))
            .Where(n => !string.IsNullOrWhiteSpace(n.HostName))
            .OrderBy(n => n.HostName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (matches.Count == 0)
            throw new InvalidOperationException(
                $"{purpose} için '{tag}' tag'ine sahip node bulunamadı. QMC > Nodes'ta node'a '{tag}' tag'ini ekleyin " +
                $"veya Nodes:{purpose}HostOverride verin. Mevcut node'lar: " +
                string.Join(", ", nodes.Select(n => $"{n.Name}[{string.Join(",", n.Tags.Select(t => t.Name))}]")));

        if (matches.Count > 1)
        {
            if (mode == MultipleNodeMode.Error)
                throw new InvalidOperationException(
                    $"{purpose} için '{tag}' tag'ine sahip birden fazla node var: {string.Join(", ", matches)}. " +
                    "Nodes:WhenMultipleNodes=First yapın veya override verin.");
            Log.Warning("{Purpose} için '{Tag}' tag'ine sahip {Count} node var; ilki kullanılıyor: {Node}",
                purpose, tag, matches.Count, matches[0]);
        }

        return (matches[0].HostName.Trim(), $"tag '{tag}' → {matches[0].Name}");
    }
}
