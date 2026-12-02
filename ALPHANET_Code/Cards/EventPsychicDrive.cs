using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Cards;

[RegisterCard(typeof(QuestCardPool))]
public sealed class EventPsychicDrive : ModCardTemplate
{
    private const int HandThreshold = 3;
    public override int MaxUpgradeLevel => 0;
    private const string HandThresholdKey = "HandThreshold";

    private bool _isDrawing;

    public EventPsychicDrive()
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
        new DynamicVar(HandThresholdKey, HandThreshold),
        new CardsVar(1)
    ];

    protected override Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        return Task.CompletedTask;
    }

    // 1. 回合开始抽完起始手牌并进入可操作阶段后：若手牌不足 3 张，立即补牌
    public override async Task AfterAutoPostPlayPhaseEntered(PlayerChoiceContext choiceContext, Player player)
    {
        if (player == Owner)
        {
            await TryDrawToThreshold(choiceContext);
        }
    }

    // 2. 任意牌打出后（含打出带弃牌/消耗效果的牌）：检查手牌是否跌破 3 张
    public override async Task AfterCardPlayed(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        if (cardPlay.Card.Owner == Owner)
        {
            await TryDrawToThreshold(choiceContext);
        }
    }

    // 3. 回合中途抽到本牌时：若此时手牌仍不足 3 张，立即补牌（跳过回合起始抽牌阶段）
    public override async Task AfterCardDrawn(PlayerChoiceContext choiceContext, CardModel card, bool fromHandDraw)
    {
        if (!fromHandDraw && card == this)
        {
            await TryDrawToThreshold(choiceContext);
        }
    }

    private async Task TryDrawToThreshold(PlayerChoiceContext choiceContext)
    {
        if (_isDrawing || Owner == null || !CombatManager.Instance.IsInProgress)
            return;

        if (Pile?.Type != PileType.Hand)
            return;

        if (!IsValidPhase(Owner.PlayerCombatState!.Phase))
            return;

        CardPile hand = PileType.Hand.GetPile(Owner);
        if (hand.Cards.Count >= HandThreshold)
            return;

        _isDrawing = true;
        try
        {
            int safetyLimit = 20;
            while (safetyLimit-- > 0 &&
                   CombatManager.Instance.IsInProgress &&
                   Pile?.Type == PileType.Hand &&
                   IsValidPhase(Owner.PlayerCombatState.Phase) &&
                   hand.Cards.Count < HandThreshold)
            {
                // 若抽牌堆和弃牌堆都空了，直接停止
                if (PileType.Draw.GetPile(Owner).Cards.Count == 0 &&
                    PileType.Discard.GetPile(Owner).Cards.Count == 0)
                {
                    break;
                }

                int drawsBefore = CombatManager.Instance.History?.Entries.OfType<CardDrawnEntry>().Count() ?? 0;

                await CardPileCmd.Draw(choiceContext, Owner);

                // 如果本次抽牌被阻止（如“无法抽牌”状态），立即跳出避免死循环
                int drawsAfter = CombatManager.Instance.History?.Entries.OfType<CardDrawnEntry>().Count() ?? 0;
                if (drawsAfter <= drawsBefore)
                {
                    break;
                }
            }
        }
        finally
        {
            _isDrawing = false;
        }
    }

    /// <summary>
    /// 沿用官方不休陀螺的阶段校验：排除回合开始抽牌前与回合结束弃牌后
    /// </summary>
    private static bool IsValidPhase(PlayerTurnPhase phase)
    {
        return (uint)(phase - 2) <= 2u;
    }
}