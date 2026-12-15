using System.Globalization;
using System.IO;
using System.Linq;
using YamlDotNet.RepresentationModel;

namespace Content.Server._DeepLagoon.ShuttleParking;

/// <summary>Restores entitled crash copies without rewinding the world's repair registry.</summary>
internal static class ParkingCompensationSnapshot
{
    internal static int RestoreObsoleteParts(YamlMappingNode root, IReadOnlyDictionary<Guid, long> generations)
    {
        var remap = new Dictionary<Guid, Guid>();
        var origins = new List<YamlMappingNode>();
        foreach (var group in ((YamlSequenceNode) root["entities"]).Children.OfType<YamlMappingNode>())
        foreach (var entity in ((YamlSequenceNode) group["entities"]).Children.OfType<YamlMappingNode>())
        {
            if (!entity.Children.TryGetValue("components", out var nodes)) continue;
            foreach (var component in ((YamlSequenceNode) nodes).Children.OfType<YamlMappingNode>())
            {
                if (component["type"].ToString() != "ShipRepairOrigin") continue;
                if (!component.Children.TryGetValue("identity", out var value) ||
                    !Guid.TryParse(value.ToString(), out var old) || old == Guid.Empty)
                    continue;
                var saved = component.Children.TryGetValue("generation", out var generation)
                    ? long.Parse(generation.ToString(), CultureInfo.InvariantCulture) : 0;
                if (saved == generations.GetValueOrDefault(old)) continue;
                if (remap.ContainsKey(old)) throw new InvalidDataException("Повторяющийся идентификатор ремонтной детали.");
                Guid replacement;
                do { replacement = Guid.NewGuid(); }
                while (generations.ContainsKey(replacement) || remap.ContainsValue(replacement));
                remap.Add(old, replacement);
                origins.Add(component);
            }
        }
        if (remap.Count == 0) return 0;
        // Includes blueprint references to the same part; cargo entity UIDs are untouched.
        var visited = new HashSet<YamlNode>(ReferenceEqualityComparer.Instance);
        Rewrite(root);
        foreach (var origin in origins) origin.Children[new YamlScalarNode("generation")] = new YamlScalarNode("0");
        return remap.Count;

        void Rewrite(YamlNode node)
        {
            if (!visited.Add(node)) return;
            switch (node)
            {
                case YamlScalarNode scalar when Guid.TryParse(scalar.Value, out var old) && remap.TryGetValue(old, out var replacement):
                    scalar.Value = replacement.ToString();
                    break;
                case YamlSequenceNode sequence:
                    foreach (var child in sequence.Children) Rewrite(child);
                    break;
                case YamlMappingNode mapping:
                    // A GUID can also be a blueprint dictionary key. Remove keys before
                    // changing scalars, otherwise their dictionary hashes become invalid.
                    var entries = mapping.Children.ToArray();
                    mapping.Children.Clear();
                    foreach (var (key, value) in entries)
                    {
                        Rewrite(key);
                        Rewrite(value);
                        mapping.Add(key, value);
                    }
                    break;
            }
        }
    }
}
