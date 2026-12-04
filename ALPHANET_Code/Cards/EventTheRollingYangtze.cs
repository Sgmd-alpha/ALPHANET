using System.Runtime.CompilerServices;
using Godot;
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
using MegaCrit.Sts2.Core.Nodes.Cards;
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

    /// <summary>
    /// 当前是否处于“在手牌中且本回合生效”的状态（用于驱动绿色边框）
    /// </summary>
    public bool IsEffectActive =>
        !_disabledThisTurn &&
        Pile?.Type == PileType.Hand &&
        CombatManager.Instance.IsInProgress;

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
        TheRollingYangtzeGlowSystem.RefreshForModel(this);
    }

    // 玩家新回合开始（抽牌前）恢复生效状态，并刷新绿色边框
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
            TheRollingYangtzeGlowSystem.RefreshForModel(this);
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

        if (PendingTriggers.TryGetValue(playedCard, out var cached))
        {
            PendingTriggers.Remove(playedCard);
            triggeredList = cached;
        }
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
                TheRollingYangtzeGlowSystem.FlashForModel(yangtze);
            }
        }

        if (totalEnergy > 0)
        {
            await PlayerCmd.GainEnergy(totalEnergy, owner);
        }
    }
}

/// <summary>
/// 直接复用原生 NCardHighlight 着色器：仅当《滚滚长江东逝水》在手牌中且本回合生效时保持绿色描边发光
/// </summary>
[HarmonyPatch]
internal static class TheRollingYangtzeGlowSystem
{
    // 绿色（与原版青色 playableColor(0, 0.957, 0.988) 和金色 gold(1, 0.784, 0) 明显区分）
    private static readonly Color ActiveGreenColor = new(0.18f, 0.62f, 0.38f, 0.98f);
    private const float ActiveShaderWidth = 0.075f;

    private sealed class CardVisualState
    {
        public bool IsHandPile;
    }

    private sealed class HighlightState
    {
        public bool IsShowingGreen;
    }

    private static readonly ConditionalWeakTable<NCard, CardVisualState> CardStates = new();
    private static readonly ConditionalWeakTable<NCardHighlight, HighlightState> HighlightStates = new();

    [HarmonyPatch(typeof(NCard), nameof(NCard.UpdateVisuals), new[] { typeof(PileType), typeof(CardPreviewMode) })]
    [HarmonyPostfix]
    public static void SyncGlowOnUpdateVisuals(NCard __instance, PileType pileType)
    {
        if (__instance == null || !GodotObject.IsInstanceValid(__instance))
            return;

        CardStates.GetOrCreateValue(__instance).IsHandPile = pileType == PileType.Hand;

        NCardHighlight? highlight = FindHighlight(__instance);
        if (highlight == null)
            return;

        if (__instance.Model is EventTheRollingYangtze yangtze &&
            pileType == PileType.Hand &&
            yangtze.IsEffectActive)
        {
            EnsureGreenShown(highlight);
        }
        else
        {
            RestoreAndHideGreen(highlight, instant: pileType != PileType.Hand);
        }
    }

    [HarmonyPatch(typeof(NCardHighlight), nameof(NCardHighlight._Ready))]
    [HarmonyPostfix]
    public static void SyncGlowOnHighlightReady(NCardHighlight __instance)
    {
        if (ShouldKeepGreen(__instance))
        {
            EnsureGreenShown(__instance);
        }
    }

    // 拦截原版对不可打出牌发出的隐藏高亮指令，保持原生绿框常亮
    [HarmonyPatch(typeof(NCardHighlight), nameof(NCardHighlight.AnimHide))]
    [HarmonyPrefix]
    public static bool KeepGreenOnAnimHide(NCardHighlight __instance)
    {
        return HandleHideIntercept(__instance);
    }

    [HarmonyPatch(typeof(NCardHighlight), nameof(NCardHighlight.AnimHideInstantly))]
    [HarmonyPrefix]
    public static bool KeepGreenOnAnimHideInstantly(NCardHighlight __instance)
    {
        return HandleHideIntercept(__instance);
    }

    [HarmonyPatch(typeof(NCardHighlight), nameof(NCardHighlight.AnimShow))]
    [HarmonyPostfix]
    public static void PreserveGreenColorOnShow(NCardHighlight __instance)
    {
        if (ShouldKeepGreen(__instance))
        {
            __instance.Modulate = ActiveGreenColor;
        }
    }

    internal static void RefreshForModel(EventTheRollingYangtze card)
    {
        NCard? node = NCard.FindOnTable(card, PileType.Hand) ?? NCard.FindOnTable(card);
        if (node == null || !GodotObject.IsInstanceValid(node))
            return;

        NCardHighlight? highlight = FindHighlight(node);
        if (highlight == null)
            return;

        if (card.IsEffectActive && IsHandNode(node, card))
        {
            EnsureGreenShown(highlight);
        }
        else
        {
            RestoreAndHideGreen(highlight, instant: false);
        }
    }

    /// <summary>
    /// 触发回能时调用，可让绿框触发原生 AnimFlash 闪烁反馈
    /// </summary>
    internal static void FlashForModel(EventTheRollingYangtze card)
    {
        if (!card.IsEffectActive)
            return;

        NCard? node = NCard.FindOnTable(card, PileType.Hand);
        if (node == null || !GodotObject.IsInstanceValid(node))
            return;

        NCardHighlight? highlight = FindHighlight(node);
        if (highlight == null || !highlight.IsInsideTree() || EnsureShaderMaterial(highlight) == null)
            return;

        highlight.Modulate = ActiveGreenColor;
        HighlightStates.GetOrCreateValue(highlight).IsShowingGreen = true;
        highlight.AnimFlash();
    }

    private static bool HandleHideIntercept(NCardHighlight highlight)
    {
        if (ShouldKeepGreen(highlight))
        {
            EnsureGreenShown(highlight);
            return false;
        }

        // 不再满足生效条件时，归还默认颜色，避免节点复用时残留绿色
        if (HighlightStates.TryGetValue(highlight, out HighlightState? state) && state.IsShowingGreen)
        {
            state.IsShowingGreen = false;
            highlight.Modulate = NCardHighlight.playableColor;
        }

        return true;
    }

    private static bool ShouldKeepGreen(NCardHighlight highlight)
    {
        if (highlight == null || !GodotObject.IsInstanceValid(highlight))
            return false;

        NCard? ownerCard = FindOwnerNCard(highlight);
        if (ownerCard == null || !GodotObject.IsInstanceValid(ownerCard))
            return false;

        return ownerCard.Model is EventTheRollingYangtze yangtze &&
               yangtze.IsEffectActive &&
               IsHandNode(ownerCard, yangtze);
    }

    private static bool IsHandNode(NCard node, EventTheRollingYangtze card)
    {
        if (CardStates.TryGetValue(node, out CardVisualState? state) && state.IsHandPile)
            return true;

        return ReferenceEquals(NCard.FindOnTable(card, PileType.Hand), node);
    }

    private static void EnsureGreenShown(NCardHighlight highlight)
    {
        if (!GodotObject.IsInstanceValid(highlight))
            return;

        ShaderMaterial? mat = EnsureShaderMaterial(highlight);
        if (mat == null)
            return;

        HighlightState state = HighlightStates.GetOrCreateValue(highlight);
        highlight.Visible = true;
        highlight.Modulate = ActiveGreenColor;

        if (!highlight.IsInsideTree())
        {
            mat.SetShaderParameter(NCardHighlight._shaderParameterWidth, ActiveShaderWidth);
            state.IsShowingGreen = true;
            return;
        }

        bool tweenRunning = highlight._curTween != null &&
                            GodotObject.IsInstanceValid(highlight._curTween) &&
                            highlight._curTween.IsRunning();

        if (!state.IsShowingGreen || (highlight.GetShaderParameter() < ActiveShaderWidth - 0.005f && !tweenRunning))
        {
            state.IsShowingGreen = true;
            highlight.AnimShow();
        }
    }

    private static void RestoreAndHideGreen(NCardHighlight highlight, bool instant)
    {
        if (!GodotObject.IsInstanceValid(highlight))
            return;

        if (!HighlightStates.TryGetValue(highlight, out HighlightState? state) || !state.IsShowingGreen)
            return;

        state.IsShowingGreen = false;
        highlight.Modulate = NCardHighlight.playableColor;

        if (EnsureShaderMaterial(highlight) == null)
            return;

        if (instant || !highlight.IsInsideTree())
        {
            highlight.AnimHideInstantly();
        }
        else
        {
            highlight.AnimHide();
        }
    }

    private static ShaderMaterial? EnsureShaderMaterial(NCardHighlight highlight)
    {
        if (highlight._shaderMaterial != null)
            return highlight._shaderMaterial;

        if (highlight.Material is ShaderMaterial mat)
        {
            highlight._shaderMaterial = mat;
            return mat;
        }

        return null;
    }

    private static NCard? FindOwnerNCard(Node node)
    {
        for (Node? cur = node.GetParent(); cur != null; cur = cur.GetParent())
        {
            if (cur is NCard nCard)
                return nCard;
        }
        return null;
    }

    private static NCardHighlight? FindHighlight(Node root)
    {
        foreach (Node child in root.GetChildren())
        {
            if (child is NCardHighlight highlight)
                return highlight;

            if (child is NCard)
                continue;

            if (child.GetChildCount() > 0)
            {
                NCardHighlight? found = FindHighlight(child);
                if (found != null)
                    return found;
            }
        }
        return null;
    }
}