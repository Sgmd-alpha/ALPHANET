using ALPHANET.Patches;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Powers;

[RegisterPower]
public sealed class InstantAffinityPower : ModPowerTemplate, IPowerTopRightText
{
    private sealed class Data
    {
        public int TriggeredThisTurn;
    }

    public override PowerType Type => PowerType.Buff;
    public override PowerStackType StackType => PowerStackType.Counter;
    public int TriggeredThisTurn => GetInternalData<Data>().TriggeredThisTurn;

    // 右上角显示“本回合已生效/总次数”（例如 0/2、1/2、2/2）
    public string? TopRightCounterText => $"{TriggeredThisTurn}/{Amount}";

    public override PowerAssetProfile AssetProfile => new(
        IconPath: $"{Entry.ResPath}/images/powers/{GetType().Name}.png",
        BigIconPath: $"{Entry.ResPath}/images/powers/{GetType().Name}.png"
    );

    protected override object InitInternalData()
    {
        return new Data();
    }

    public override Task BeforeSideTurnStart(
        PlayerChoiceContext choiceContext,
        CombatSide side,
        IReadOnlyList<Creature> participants,
        ICombatState combatState)
    {
        if (side == Owner.Side && participants.Contains(Owner))
        {
            GetInternalData<Data>().TriggeredThisTurn = 0;
            InvokeDisplayAmountChanged();
        }
        return Task.CompletedTask;
    }

    public override Task AfterCardDrawn(PlayerChoiceContext choiceContext, CardModel card, bool fromHandDraw)
    {
        if (card.Owner != Owner.Player)
            return Task.CompletedTask;

        Data data = GetInternalData<Data>();
        if (data.TriggeredThisTurn >= Amount)
            return Task.CompletedTask;

        // 判定条件：攻击或技能牌，且当前不具有“保留”关键词
        bool isAttackOrSkill = card.Type == CardType.Attack || card.Type == CardType.Skill;
        bool hasRetain = card.Keywords != null && card.Keywords.Contains(CardKeyword.Retain);

        if (isAttackOrSkill && !hasRetain)
        {
            data.TriggeredThisTurn++;
            InvokeDisplayAmountChanged();
            Flash();

            // 1. 获得保留
            CardCmd.ApplyKeyword(card, CardKeyword.Retain);

            // 2. 在本场战斗中升级
            if (card.IsUpgradable)
            {
                CardCmd.Upgrade(card);
            }
        }

        return Task.CompletedTask;
    }
}