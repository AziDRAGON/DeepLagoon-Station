using Content.Shared.EntityEffects;
using Robust.Shared.Prototypes;

namespace Content.Server._DeepLagoon.Species.Ariral;

/// <summary>Protection against ariral blood and sweat stays on the treated body.</summary>
[RegisterComponent]
public sealed partial class ArinaxImmunityComponent : Component;

public sealed partial class ApplyArinax : EntityEffect
{
    public override void Effect(EntityEffectBaseArgs args)
    {
        if (args is not EntityEffectReagentArgs { Source: { } source, OrganEntity: not null })
            return;

        args.EntityManager.System<AriralContactSystem>().ApplyArinax(args.TargetEntity, source);
    }

    protected override string ReagentEffectGuidebookText(IPrototypeManager prototype, IEntitySystemManager entSys)
        => Loc.GetString("arinax-guide-effect");
}

// Only the harmful effects of AriralBlood and AriralSweat opt into this condition.
public sealed partial class AriralToxinSusceptible : EntityEffectCondition
{
    public override bool Condition(EntityEffectBaseArgs args) =>
        !args.EntityManager.System<AriralContactSystem>().IsProtected(args.TargetEntity);

    public override string GuidebookExplanation(IPrototypeManager prototype) =>
        Loc.GetString("arinax-guide-susceptible");
}
