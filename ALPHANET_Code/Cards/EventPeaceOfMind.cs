using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.ValueProps;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Cards;

[RegisterCard(typeof(QuestCardPool))]
public sealed class EventPeaceOfMind : ModCardTemplate
{
    private const decimal MaxHpLoss = 8m;
    public override int MaxUpgradeLevel => 0;
    private const string DamageCapKey = "DamageCap";

    private bool _pendingExhaust;

    public EventPeaceOfMind()
        : base(-1, CardType.Quest, CardRarity.Quest, TargetType.Self)
    {
    }

    public override CardAssetProfile AssetProfile => new(
        PortraitPath: $"{Entry.ResPath}/images/cards/{GetType().Name}.png"
    );

    public override IEnumerable<CardKeyword> CanonicalKeywords =>
    [
        CardKeyword.Retain,
        CardKeyword.Unplayable
    ];

    protected override IEnumerable<DynamicVar> CanonicalVars =>
    [
        new DynamicVar(DamageCapKey, MaxHpLoss)
    ];

    protected override IEnumerable<IHoverTip> AdditionalHoverTips =>
    [
        HoverTipFactory.FromKeyword(CardKeyword.Exhaust)
    ];

    protected override Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        return Task.CompletedTask;
    }

    // 1. 在实际扣除生命前拦截：只要即将失去的生命 > 8，就钳制为 8 并标记待消耗
    public override decimal ModifyHpLostAfterOsty(
        Creature target,
        decimal amount,
        ValueProp props,
        Creature? dealer,
        CardModel? cardSource,
        DamagePreviewTiming timing)
    {
        if (Pile?.Type != PileType.Hand || Owner == null || target != Owner.Creature)
            return amount;

        if (_pendingExhaust || amount <= MaxHpLoss)
            return amount;

        _pendingExhaust = true;
        return MaxHpLoss;
    }

    // 2. 该次伤害结算完毕后立刻消耗此牌（多段攻击时会在第一段后消耗，不挡后续段数）
    public override async Task AfterDamageReceived(
        PlayerChoiceContext choiceContext,
        Creature target,
        DamageResult result,
        ValueProp props,
        Creature? dealer,
        CardModel? cardSource)
    {
        if (!_pendingExhaust || Owner == null || target != Owner.Creature)
            return;

        _pendingExhaust = false;

        if (Pile?.Type == PileType.Hand)
        {
            await CardCmd.Exhaust(choiceContext, this);
        }
    }
}