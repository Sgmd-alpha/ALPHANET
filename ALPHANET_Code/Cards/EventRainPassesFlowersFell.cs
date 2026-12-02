using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.ValueProps;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Cards;

[RegisterCard(typeof(QuestCardPool))]
public sealed class EventRainPassesFlowersFell : ModCardTemplate
{
    public override int MaxUpgradeLevel => 0;
    public EventRainPassesFlowersFell()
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
        // 被动效果格挡通常使用 Unpowered（不受敏捷/脆弱影响）；若希望吃敏捷，改成 ValueProp.Move 即可
        new BlockVar(4m, ValueProp.Unpowered)
    ];

    protected override IEnumerable<IHoverTip> AdditionalHoverTips =>
    [
        HoverTipFactory.FromKeyword(CardKeyword.Exhaust),
        HoverTipFactory.Static(StaticHoverTip.Block)
    ];

    protected override Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// 在回合结束自动弃手牌（Flush）前夕触发：将原本会被自动丢弃的手牌改为消耗，并逐张获得格挡
    /// </summary>
    public override async Task BeforeFlushLate(PlayerChoiceContext choiceContext, Player player)
    {
        if (Pile?.Type != PileType.Hand || Owner == null || player != Owner || CombatState == null)
            return;

        // 若存在符文金字塔、均衡等“回合结束不弃手牌”效果，则不会发生自动丢弃，直接跳过
        if (!Hook.ShouldFlush(CombatState, Owner))
            return;

        // 筛选出即将因回合结束而被自动丢弃的手牌（排除保留牌与自带虚无消耗的牌）
        List<CardModel> cardsToExhaust = PileType.Hand.GetPile(Owner).Cards
            .Where(c => c != this && WillBeAutoDiscardedAtTurnEnd(c))
            .ToList();

        if (cardsToExhaust.Count == 0)
            return;

        foreach (CardModel card in cardsToExhaust)
        {
            if (card.Pile?.Type != PileType.Hand ||
                Owner.Creature.IsDead ||
                !CombatManager.Instance.IsInProgress)
            {
                continue;
            }

            await CardCmd.Exhaust(choiceContext, card);
            await CreatureCmd.GainBlock(Owner.Creature, DynamicVars.Block, null);
        }
    }

    private static bool WillBeAutoDiscardedAtTurnEnd(CardModel card)
    {
        // 带有“保留”词条的牌不会在回合结束被丢弃
        if (card.Keywords.Contains(CardKeyword.Retain) || card.ShouldRetainThisTurn)
            return false;

        // 带有“虚无”词条的牌在回合结束是自动消耗而非丢弃，不计入本牌效果
        if (card.Keywords.Contains(CardKeyword.Ethereal))
            return false;

        return true;
    }
}