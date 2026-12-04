using System.Reflection;
using System.Runtime.CompilerServices;
using ALPHANET.Keywords;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Powers;

[RegisterPower]
public sealed class MasterPlanPower : ModPowerTemplate
{
    public override PowerType Type => PowerType.None;
    public override PowerStackType StackType => PowerStackType.Counter;
    protected override bool IsVisibleInternal => false;

    private const string TrackedCardsVarKey = "TrackedCards";

    // 记录被《运筹帷幄》放入抽牌堆底端、尚未被首次抽到的卡牌实例
    private readonly List<CardModel> _trackedCards = new();

    public override PowerAssetProfile AssetProfile => new(
        IconPath: $"{Entry.ResPath}/images/powers/{GetType().Name}.png",
        BigIconPath: $"{Entry.ResPath}/images/powers/{GetType().Name}.png"
    );

    // 1. 声明动态文本变量：用于在状态描述里实时显示被压在牌底的卡牌名字
    protected override IEnumerable<DynamicVar> CanonicalVars =>
    [
        new StringVar(TrackedCardsVarKey)
    ];

    // 2. 鼠标悬停在状态图标上时，直接在旁边弹出被压在牌底的那张牌的完整卡面预览
    protected override IEnumerable<IHoverTip> AdditionalHoverTips =>
        _trackedCards
            .Where(c => c != null)
            .Select(c => HoverTipFactory.FromCard(c))
            .Append(HoverTipFactory.FromPower<NoDrawPower>());

    public void TrackCard(CardModel card)
    {
        if (!_trackedCards.Contains(card))
        {
            _trackedCards.Add(card);
            CardCmd.ApplyKeyword(card, ALPHANETKeywords.MasterPlanMark);
            UpdateTrackedCardsText();
        }
    }

    private void UpdateTrackedCardsText()
    {
        if (DynamicVars.TryGetValue(TrackedCardsVarKey, out var dynVar) && dynVar is StringVar strVar)
        {
            strVar.StringValue = _trackedCards.Count > 0
                ? string.Join("、", _trackedCards.Select(c => $"[gold]{c.Title}[/gold]"))
                : "";
        }
    }

    public override async Task AfterCardDrawn(PlayerChoiceContext choiceContext, CardModel card, bool fromHandDraw)
    {
        if (card.Owner != Owner.Player) return;

        // 如果抽到的正是被《运筹帷幄》压在牌底的那张牌（且是此后第一次抽到）
        if (_trackedCards.Remove(card))
        {
            CardCmd.RemoveKeyword(card, ALPHANETKeywords.MasterPlanMark);
            UpdateTrackedCardsText();
            Flash();

            // 1. 施加“不能再抽牌”，并标记为严格禁抽（连同当前未完的抽牌批次与回合开始抽牌一并截断）
            await PowerCmd.Apply<NoDrawPower>(choiceContext, Owner, 1m, Owner, null);
            NoDrawPower? noDraw = Owner.Powers.OfType<NoDrawPower>().FirstOrDefault();
            if (noDraw != null)
            {
                MasterPlanStrictNoDrawPatch.MarkStrict(noDraw);
            }

            // 2. 减少一层运筹帷幄计数，若所有追踪牌都已触发完毕则移除此状态
            if (_trackedCards.Count == 0 || Amount <= 1m)
            {
                await PowerCmd.Remove(this);
            }
            else
            {
                await PowerCmd.Decrement(this);
            }
        }
    }
}

/// <summary>
/// 截断同一 DrawInternal 批次内剩余的抽牌（包括回合开始抽 5 张、遗物抽 3 张等），且阻止后续 ShuffleIfNecessary 洗牌
/// </summary>
[HarmonyPatch]
internal static class MasterPlanStrictNoDrawPatch
{
    private sealed class StrictMarker { }

    // 绑定到具体的 NoDrawPower 实例：回合结束 NoDrawPower 移除后自动失效并随 GC 回收，不影响其他普通禁抽牌
    private static readonly ConditionalWeakTable<NoDrawPower, StrictMarker> StrictNoDrawPowers = new();

    internal static void MarkStrict(NoDrawPower power)
    {
        StrictNoDrawPowers.GetOrCreateValue(power);
    }

    internal static bool TryGetStrictNoDraw(Player? player, out NoDrawPower? strictNoDraw)
    {
        strictNoDraw = null;
        if (player?.Creature?.Powers == null)
            return false;

        foreach (NoDrawPower power in player.Creature.Powers.OfType<NoDrawPower>())
        {
            if (StrictNoDrawPowers.TryGetValue(power, out _))
            {
                strictNoDraw = power;
                return true;
            }
        }

        return false;
    }

    // 命中 DrawInternal 的 for 循环开头（在 ShuffleIfNecessary 之前），返回 false 即可立刻 break 出循环
    [HarmonyPatch(typeof(CardPileCmd), "CheckIfDrawIsPossibleAndShowThoughtBubbleIfNot")]
    [HarmonyPrefix]
    public static bool StopMidBatchDrawIfStrictNoDraw(
        [HarmonyArgument(0)] Player? player,
        ref bool __result)
    {
        if (TryGetStrictNoDraw(player, out NoDrawPower? strictNoDraw))
        {
            strictNoDraw!.Flash();
            __result = false;
            return false;
        }

        return true;
    }
}

/// <summary>
/// 拦截后续开启的新抽牌批次（无论 fromHandDraw 为 true 还是 false），保证回合开始前抽到标记牌也能锁死回合开始的抽牌
/// </summary>
[HarmonyPatch]
internal static class MasterPlanHookShouldDrawPatch
{
    [HarmonyTargetMethod]
    public static MethodBase TargetMethod()
    {
        return AccessTools.GetDeclaredMethods(typeof(Hook))
            .First(m => m.Name == nameof(Hook.ShouldDraw) && m.GetParameters().Length == 4);
    }

    [HarmonyPostfix]
    public static void BlockNewDrawBatchIfStrictNoDraw(
        [HarmonyArgument(1)] Player? player,
        [HarmonyArgument(3)] ref AbstractModel? modifier,
        ref bool __result)
    {
        if (!__result)
            return;

        if (MasterPlanStrictNoDrawPatch.TryGetStrictNoDraw(player, out NoDrawPower? strictNoDraw))
        {
            modifier = strictNoDraw;
            __result = false;
        }
    }
}