using System.Runtime.CompilerServices;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Cards;

[RegisterCard(typeof(QuestCardPool))]
public sealed class EventTheRollingYangtze : ModCardTemplate
{
    private bool _disabledThisTurn;
    public override int MaxUpgradeLevel => 0;

    /// <summary>
    /// 本回合是否已因离开过手牌而失效
    /// </summary>
    public bool IsDisabledThisTurn
    {
        get => _disabledThisTurn;
        private set
        {
            AssertMutable();
            _disabledThisTurn = value;
        }
    }

    public EventTheRollingYangtze()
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
        new EnergyVar(1)
    ];

    protected override Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        return Task.CompletedTask;
    }

    internal void MarkDisabledThisTurn()
    {
        if (!IsMutable) return;
        IsDisabledThisTurn = true;
    }

    // 玩家新回合开始（抽牌前）恢复生效状态
    public override Task BeforeSideTurnStart(
        PlayerChoiceContext choiceContext,
        CombatSide side,
        IReadOnlyList<Creature> participants,
        ICombatState combatState)
    {
        if (side == CombatSide.Player &&
            Owner != null &&
            participants.Contains(Owner.Creature) &&
            IsMutable)
        {
            IsDisabledThisTurn = false;
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// 通过 RemoveFromCurrentPile + BeforeCardPlayed 双重兜底，精准捕获出牌前手牌位置与离手失效
/// </summary>
[HarmonyPatch]
internal static class TheRollingYangtzeTracker
{
    private static readonly ConditionalWeakTable<CardModel, List<EventTheRollingYangtze>> PendingTriggers = new();

    // 1. 任何牌离开当前牌堆前必经此方法：
    //    - 若是《滚滚长江东逝水》离开手牌：立刻标记本回合失效
    //    - 若是其他牌离开手牌：立刻记录它右侧所有生效中的《滚滚长江东逝水》
    [HarmonyPatch(typeof(CardModel), nameof(CardModel.RemoveFromCurrentPile))]
    [HarmonyPrefix]
    public static void OnBeforeRemoveFromCurrentPile(CardModel __instance)
    {
        // 先清掉这张牌可能残留的旧记录（防止从弃牌堆打出时误用旧数据）
        PendingTriggers.Remove(__instance);

        if (__instance.Pile?.Type != PileType.Hand)
            return;

        if (__instance is EventTheRollingYangtze yangtze)
        {
            yangtze.MarkDisabledThisTurn();
            return;
        }

        List<EventTheRollingYangtze>? triggered = FindActiveYangtzeOnRight(__instance, __instance.Pile.Cards);
        if (triggered != null)
        {
            PendingTriggers.Add(__instance, triggered);
        }
    }

    // 2. 出牌结算前发放能量
    [HarmonyPatch(typeof(Hook), nameof(Hook.BeforeCardPlayed))]
    [HarmonyPostfix]
    public static void GrantEnergyBeforeCardPlayed(CardPlay cardPlay, ref Task __result)
    {
        CardModel? playedCard = cardPlay?.Card;
        if (playedCard == null) return;

        List<EventTheRollingYangtze>? triggeredList = null;

        // 情况 A：如果此时牌已经从手牌移出（进入 Play 区），直接取 RemoveFromCurrentPile 阶段存好的记录
        if (PendingTriggers.TryGetValue(playedCard, out var cached))
        {
            PendingTriggers.Remove(playedCard);
            triggeredList = cached;
        }
        // 情况 B：如果引擎先调 BeforeCardPlayed、后移牌，此时牌还在手牌里，直接现场扫描右侧
        else if (playedCard.Pile?.Type == PileType.Hand)
        {
            triggeredList = FindActiveYangtzeOnRight(playedCard, playedCard.Pile.Cards);
        }

        if (triggeredList == null || triggeredList.Count == 0)
            return;

        Task originalTask = __result;
        __result = ExecuteBeforePlayThenGainEnergyAsync(playedCard, triggeredList, originalTask);
    }

    private static List<EventTheRollingYangtze>? FindActiveYangtzeOnRight(
        CardModel playedCard,
        IReadOnlyList<CardModel> handCards)
    {
        int playedIndex = -1;
        for (int i = 0; i < handCards.Count; i++)
        {
            if (ReferenceEquals(handCards[i], playedCard))
            {
                playedIndex = i;
                break;
            }
        }

        if (playedIndex < 0)
            return null;

        List<EventTheRollingYangtze>? triggered = null;
        for (int i = playedIndex + 1; i < handCards.Count; i++)
        {
            if (handCards[i] is EventTheRollingYangtze yangtze &&
                !yangtze.IsDisabledThisTurn &&
                yangtze.Owner == playedCard.Owner)
            {
                triggered ??= new List<EventTheRollingYangtze>();
                triggered.Add(yangtze);
            }
        }

        return triggered;
    }

    private static async Task ExecuteBeforePlayThenGainEnergyAsync(
        CardModel playedCard,
        List<EventTheRollingYangtze> triggeredList,
        Task originalBeforePlayTask)
    {
        await originalBeforePlayTask;

        var owner = playedCard.Owner;
        if (owner == null || !CombatManager.Instance.IsInProgress)
            return;

        int totalEnergy = 0;
        foreach (EventTheRollingYangtze yangtze in triggeredList)
        {
            if (yangtze.Pile?.Type == PileType.Hand &&
                !yangtze.IsDisabledThisTurn &&
                yangtze.Owner == owner)
            {
                totalEnergy += yangtze.DynamicVars.Energy.IntValue;
            }
        }

        if (totalEnergy > 0)
        {
            await PlayerCmd.GainEnergy(totalEnergy, owner);
        }
    }
}