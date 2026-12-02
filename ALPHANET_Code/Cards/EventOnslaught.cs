using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.ValueProps;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Cards;

[RegisterCard(typeof(QuestCardPool))]
public sealed class EventOnslaught : ModCardTemplate
{
    private const decimal DamageThreshold = 150m;
    public override int MaxUpgradeLevel => 0;
    private const string ThresholdKey = "Threshold";
    private const string AccumulatedKey = "AccumulatedDamage";
    private const string TempStrengthKey = "TempStrength";

    private decimal _accumulatedDamage;

    private decimal AccumulatedDamage
    {
        get => _accumulatedDamage;
        set
        {
            AssertMutable();
            _accumulatedDamage = value;
            if (DynamicVars.ContainsKey(AccumulatedKey))
            {
                DynamicVars[AccumulatedKey].BaseValue = value;
            }
        }
    }

    public EventOnslaught()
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
        new DynamicVar(ThresholdKey, DamageThreshold),
        new DynamicVar(AccumulatedKey, 0m),
        new EnergyVar(1),
        new CardsVar(3),
        new DynamicVar(TempStrengthKey, 3m)
    ];

    protected override IEnumerable<IHoverTip> AdditionalHoverTips =>
    [
        HoverTipFactory.FromPower<StrengthPower>()
    ];

    protected override Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        return Task.CompletedTask;
    }

    public override async Task AfterDamageGiven(
        PlayerChoiceContext choiceContext,
        Creature? dealer,
        DamageResult result,
        ValueProp props,
        Creature target,
        CardModel? cardSource)
    {
        // 1. 必须在手牌中，且伤害来源是持有者本人
        if (Pile?.Type != PileType.Hand || Owner == null || dealer != Owner.Creature)
            return;

        // 2. 仅统计攻击伤害（带有 Move 标记且非 Unpowered 伤害，排除荆棘/中毒/反伤等）
        if (!props.HasFlag(ValueProp.Move) || props.HasFlag(ValueProp.Unpowered))
            return;

        // 默认按实际造成的未格挡伤害统计；若希望打在敌人格挡上的伤害也计入，改为 result.TotalDamage
        decimal dealt = result.UnblockedDamage;
        if (dealt <= 0m)
            return;

        AccumulatedDamage += dealt;

        // 3. 按阈值取整触发（如累计 450 点 -> triggers = 3，余数 0）
        int triggers = (int)(AccumulatedDamage / DamageThreshold);
        if (triggers <= 0)
            return;

        AccumulatedDamage %= DamageThreshold;

        int totalEnergy = triggers * DynamicVars.Energy.IntValue;
        int totalDraw = triggers * DynamicVars.Cards.IntValue;
        decimal totalTempStrength = triggers * DynamicVars[TempStrengthKey].BaseValue;

        if (totalEnergy > 0)
        {
            await PlayerCmd.GainEnergy(totalEnergy, Owner);
        }

        if (totalDraw > 0)
        {
            await CardPileCmd.Draw(choiceContext, totalDraw, Owner);
        }

        // if (totalTempStrength > 0m)
        // {
        //     await PowerCmd.Apply<TemporaryStrengthPower>(
        //         choiceContext,
        //         Owner.Creature,
        //         totalTempStrength,
        //         Owner.Creature,
        //         this);
        // }
    }

    protected override void AfterCloned()
    {
        base.AfterCloned();
        if (AccumulatedDamage > 0m && DynamicVars.ContainsKey(AccumulatedKey))
        {
            DynamicVars[AccumulatedKey].BaseValue = AccumulatedDamage;
        }
    }
}