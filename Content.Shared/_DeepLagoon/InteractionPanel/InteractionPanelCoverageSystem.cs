using System.Collections.Generic;
using Content.Shared.Humanoid;
using Content.Shared.Inventory;
using Content.Shared.IdentityManagement.Components;

namespace Content.Shared._DeepLagoon.InteractionPanel;

public sealed partial class InteractionPanelCoverageSystem : EntitySystem
{
    [Dependency] private InventorySystem _inventory = default!;

    // Only reuse this snapshot while evaluating a single list of actions.
    public readonly record struct Coverage(bool ClosedLower, bool BodyCovered, HashSet<string>? Parts)
    {
        public bool Covers(string? part)
        {
            if (part == null) return false;
            // The helmet covers the face and neck separately. Surface contact can be through clothing.
            if (BodyCovered && part is not ("mouth" or "cheek" or "neck" or "surface" or "head" or "ears"))
                return true;
            part = Normalize(part);
            return ClosedLower && IsIntimate(part) || Parts?.Contains(part) == true;
        }
    }

    public static bool IsIntimate(string part) => part is "penis" or "anus" or "vagina" or "testicles";

    public bool IsCovered(EntityUid uid, string? part) =>
        part != null && GetCoverage(uid).Covers(part);

    public Coverage GetCoverage(EntityUid uid)
    {
        if (!TryComp<HumanoidAppearanceComponent>(uid, out var body) ||
            !TryComp<InventoryComponent>(uid, out var inventory))
            return default;

        var closedLower = false;
        var bodyCovered = false;
        HashSet<string>? parts = null;
        var slots = _inventory.GetSlotEnumerator((uid, inventory), SlotFlags.WITHOUT_POCKET & ~SlotFlags.SUITSTORAGE);
        while (slots.NextItem(out var item, out var slot))
        {
            TryComp<InteractionPanelCoverageComponent>(item, out var coverage);
            // Visual exposure can never bypass pants or underwear. Layers only add restrictions.
            if ((slot.SlotFlags & SlotFlags.UNDERWEARBOTTOM) != 0 ||
                (slot.SlotFlags & SlotFlags.INNERCLOTHING) != 0 && coverage?.OpenHem != true)
                closedLower = true;
            // A full facepiece reaches the neck. Glasses plus a small mouth covering do not.
            if ((slot.SlotFlags & (SlotFlags.HEAD | SlotFlags.MASK)) != 0 &&
                TryComp<IdentityBlockerComponent>(item, out var face) && face.Enabled &&
                face.Coverage == IdentityBlockerCoverage.FULL)
                (parts ??= new()).Add("neck");
            if (coverage == null) continue;
            if (coverage.CoversBody && (slot.SlotFlags & SlotFlags.OUTERCLOTHING) != 0)
                bodyCovered = true;
            foreach (var part in coverage.Covers)
            {
                if (closedLower && IsIntimate(part)) continue;
                if (IsIntimate(part) || !IsExposed(body, part))
                    (parts ??= new()).Add(part);
            }
        }
        return new Coverage(closedLower, bodyCovered, parts);
    }

    private static bool IsExposed(HumanoidAppearanceComponent body, string part)
    {
        foreach (var feature in body.BodyFeatures)
            if (feature.Part == part && feature.Enabled && feature.Visibility == 2 && feature.ShowThroughClothing)
                return true;
        return false;
    }

    public static string Normalize(string part) => part switch
    {
        "urethra" => "penis",
        "nipples" => "breasts",
        _ => part,
    };
}
