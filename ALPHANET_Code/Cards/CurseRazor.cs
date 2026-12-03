using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.ValueProps;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Cards;

[RegisterCard(typeof(CurseCardPool))]
public sealed class CurseRazor : ModCardTemplate
{
    public override int MaxUpgradeLevel => 0;
    private const string HpLossKey = "HpLoss";

    public CurseRazor()
        : base(-1, CardType.Curse, CardRarity.Curse, TargetType.None)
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
        new DamageVar(6m, ValueProp.Unpowered),
        new DynamicVar(HpLossKey, 2m)
    ];

    protected override Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        return Task.CompletedTask;
    }

    public override async Task AfterCardDrawn(PlayerChoiceContext choiceContext, CardModel card, bool fromHandDraw)
    {
        if (Pile?.Type != PileType.Hand || Owner == null || CombatState == null)
            return;

        // 仅在玩家回合内的主动/效果抽牌触发
        if (fromHandDraw ||
            CombatState.CurrentSide != CombatSide.Player ||
            card.Owner != Owner ||
            ReferenceEquals(card, this))
        {
            return;
        }

        if (Owner.Creature.IsDead || !CombatManager.Instance.IsInProgress || CombatManager.Instance.IsOverOrEnding)
            return;

        // 1. 对所有敌人造成 6 点无加成伤害
        if (CombatState.HittableEnemies.Any())
        {
            await CreatureCmd.Damage(
                choiceContext,
                CombatState.HittableEnemies,
                DynamicVars.Damage.BaseValue,
                ValueProp.Unpowered,
                Owner.Creature);
        }

        // 若群伤已直接结束战斗，则不再扣除自身生命
        if (Owner.Creature.IsDead || !CombatManager.Instance.IsInProgress || CombatManager.Instance.IsOverOrEnding)
            return;

        // 2. 自身失去 2 点生命
        await CreatureCmd.Damage(
            choiceContext,
            Owner.Creature,
            DynamicVars[HpLossKey].BaseValue,
            ValueProp.Unblockable | ValueProp.Unpowered,
            this,
            null);
    }
}