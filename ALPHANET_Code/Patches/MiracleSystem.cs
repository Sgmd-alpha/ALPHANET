using System.Runtime.CompilerServices;
using ALPHANET.Cards;
using ALPHANET.Tags;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.ValueProps;

namespace ALPHANET.Systems;

/// <summary>
/// 供需要自定义每点透支能量基础生命代价的奇迹牌实现（默认值为 3）
/// </summary>
public interface ICustomMiracleCost
{
    int BaseMiracleHpPerEnergy { get; }
}

[HarmonyPatch]
public static class MiracleSystem
{
private class MiraclePlayRecord
{
public int Deficit;
public bool IsZeroCostMiracle;
}

// 记录每张正在打出的奇迹卡的透支差额与 0 费状态  
private static readonly ConditionalWeakTable<CardModel, MiraclePlayRecord> _playRecords = new();  

// =========================================================  
// 跨战斗安全隔离的“本场战斗奇迹触发次数”统计器（供《奇迹之雨》等直接读取）  
// =========================================================  
private class MiracleCombatTracker  
{  
    public WeakReference<ICombatState>? CombatRef;  
    public int TotalTriggersInCombat = 0;  

    public int GetCount(ICombatState? currentCombat)  
    {  
        if (currentCombat == null || CombatRef == null) return 0;  
        if (CombatRef.TryGetTarget(out var recorded) && ReferenceEquals(recorded, currentCombat))  
            return TotalTriggersInCombat;  
        return 0;  
    }  

    public void Increment(ICombatState? currentCombat)  
    {  
        if (currentCombat == null) return;  
        if (CombatRef != null && CombatRef.TryGetTarget(out var recorded) && ReferenceEquals(recorded, currentCombat))  
        {  
            TotalTriggersInCombat++;  
        }  
        else  
        {  
            CombatRef = new WeakReference<ICombatState>(currentCombat);  
            TotalTriggersInCombat = 1;  
        }  
    }  
}  

private static readonly ConditionalWeakTable<Creature, MiracleCombatTracker> _combatTrackers = new();  

/// <summary>  
/// 获取指定生物在本场战斗中触发“奇迹”效果的总次数（供《奇迹之雨》等调用）  
/// </summary>  
public static int GetMiracleTriggerCount(Creature? creature)  
{  
    if (creature == null || creature.CombatState == null) return 0;  
    return _combatTrackers.GetOrCreateValue(creature).GetCount(creature.CombatState);  
}  

/// <summary>  
/// 当玩家触发奇迹效果时广播的异步事件（供《天赐良机》、《奇迹助力》等能力订阅）  
/// 参数：(choiceContext, card, cardPlay, hpLost)  
/// </summary>  
public static event Func<PlayerChoiceContext, CardModel, CardPlay, int, Task>? OnMiracleTriggered;  
// =========================================================  
// 1. 允许能量不足时打出奇迹卡（严格遵守凡庸等 BlockedByHook 限制）  
// =========================================================  
[HarmonyPatch(typeof(CardModel), nameof(CardModel.CanPlay),  
    [typeof(UnplayableReason), typeof(AbstractModel)],  
    [ArgumentType.Out, ArgumentType.Out])]  
[HarmonyPostfix]  
public static void RepulsionPlayableWithArgs(
    CardModel __instance, 
    ref bool __result, 
    ref UnplayableReason reason, 
    ref AbstractModel? preventer)  
{  
    if (__instance?.Tags == null || !__instance.Tags.Contains(ALPHANETTags.Miracle)) 
        return;

    if (!__result && (reason & UnplayableReason.EnergyCostTooHigh) != 0)  
    {  
        // 1. 剥离“能量不足”这一项原因
        UnplayableReason remainingReasons = reason & ~UnplayableReason.EnergyCostTooHigh;

        // 2. 如果官方的 CanPlay 在检测到能量不足时提前 return 了（还没来得及跑后面的凡庸 Hook 检查），
        //    我们在这里主动补跑一次 Hook.ShouldPlay 检查，绝不让奇迹卡绕过凡庸！
        if (remainingReasons == UnplayableReason.None && __instance.CombatState != null)
        {
            if (!Hook.ShouldPlay(__instance.CombatState, __instance, out AbstractModel? hookPreventer, AutoPlayType.None))
            {
                remainingReasons |= UnplayableReason.BlockedByHook;
                preventer = hookPreventer;
            }
        }

        // 3. 只有当剥离能量不足、且通过了凡庸等所有 Hook 检查后，才真正允许打出！
        reason = remainingReasons;
        if (reason == UnplayableReason.None)
        {
            __result = true;
        }
    }  
}  

[HarmonyPatch(typeof(CardModel), nameof(CardModel.CanPlay), [])]  
[HarmonyPostfix]  
public static void RepulsionPlayableNoArgs(CardModel __instance, ref bool __result)  
{  
    // 直接复用带参的 CanPlay 逻辑，彻底消灭两边判定不一致导致的越狱打出 Bug！
    if (!__result && __instance?.Tags != null && __instance.Tags.Contains(ALPHANETTags.Miracle))  
    {  
        __result = __instance.CanPlay(out _, out _);
    }  
}

// =========================================================  
// 2. 拦截扣费瞬间：记录能量差额（红光触发）或 0 费打出（金光触发）  
// =========================================================  
[HarmonyPatch(typeof(CardModel), nameof(CardModel.SpendEnergy))]  
[HarmonyPrefix]  
public static void InterceptSpendEnergy(CardModel __instance, ref int amount)  
{  
    if (__instance?.Tags != null && __instance.Tags.Contains(ALPHANETTags.Miracle))  
    {  
        if (__instance.Owner?.PlayerCombatState != null)  
        {  
            int currentEnergy = __instance.Owner.PlayerCombatState.Energy;  
            var record = _playRecords.GetOrCreateValue(__instance);  

            if (amount > currentEnergy)  
            {  
                // 情况 A：能量不足，透支能量触发奇迹（红光）  
                record.Deficit = amount - currentEnergy;  
                record.IsZeroCostMiracle = false;  
                amount = currentEnergy;  
            }  
            else if (amount == 0)  
            {  
                // 情况 B：当前耗能为 0 的奇迹卡，免费触发奇迹（金光）  
                record.Deficit = 0;  
                record.IsZeroCostMiracle = true;  
            }  
            else  
            {  
                // 正常支付足额非 0 能量打出，未触发奇迹  
                record.Deficit = 0;  
                record.IsZeroCostMiracle = false;  
            }
        }  
    }  
}  

// =========================================================  
// 3. 奇迹卡金框与红框高亮逻辑  
// =========================================================  
[HarmonyPatch(typeof(CardModel), "get_ShouldGlowGold")]  
[HarmonyPostfix]  
public static void HandleMiracleGlowGold(CardModel __instance, ref bool __result)  
{  
    if (__instance?.Tags == null || !__instance.Tags.Contains(ALPHANETTags.Miracle) || __result) return;  
    if (__instance.EnergyCost == null) return;  

    // 只有在当前确实能打出（未被凡庸等阻挡）时，0费才亮金框
    int actualCost = Math.Max(0, __instance.EnergyCost.GetWithModifiers(CostModifiers.All));  
    if (actualCost == 0 && __instance.CanPlay(out _, out _)) 
    {
        __result = true;  
    }
}  

[HarmonyPatch(typeof(CardModel), "get_ShouldGlowRed")]  
[HarmonyPostfix]  
public static void HandleMiracleGlowRed(CardModel __instance, ref bool __result)  
{  
    if (__instance?.Tags == null || !__instance.Tags.Contains(ALPHANETTags.Miracle)) return;  
    if (__instance.Owner?.PlayerCombatState == null) return;  

    int currentEnergy = __instance.Owner.PlayerCombatState.Energy;  
    int actualCost = Math.Max(0, __instance.EnergyCost.GetWithModifiers(CostModifiers.All));  

    // 能量不足，但通过了 CanPlay（说明没有被凡庸等其他原因阻挡）时，才亮红框
    if (actualCost > currentEnergy && __instance.CanPlay(out _, out _)) 
    {
        __result = true;  
    }
}
// =========================================================  
// 4. 拦截官方 OnPlayWrapper 内部的 Hook.BeforeCardPlayed(combatState, cardPlay)  
//    在卡牌 OnPlay 真正执行前，全自动完成奇迹扣血与事件广播
// =========================================================  
[HarmonyPatch(typeof(Hook), nameof(Hook.BeforeCardPlayed))]
[HarmonyPostfix]
public static void AutoPayMiracleBeforeCardPlayed(
    CardPlay cardPlay,
    ref Task __result)
{
    CardModel? card = cardPlay?.Card;
    if (card?.Tags == null || !card.Tags.Contains(ALPHANETTags.Miracle))
        return;

    // 延迟施法释放的幻影牌已在手动暂存时结算过奇迹代价与计数，此处跳过防止 0 费奇迹双触发
    if (DelayedCastSystem.IsDelayedPhantomPlay(card))
        return;

    Task originalTask = __result;
    __result = ExecuteBeforePlayThenMiracleAsync(card, cardPlay!, originalTask);
}

private static async Task ExecuteBeforePlayThenMiracleAsync(  
    CardModel card,  
    CardPlay cardPlay,  
    Task originalBeforePlayTask)  
{  
    // 1. 先等待原版 BeforeCardPlayed 钩子完成  
    await originalBeforePlayTask;  

    // 2. 在进入卡牌的 OnPlay 之前，自动结算奇迹代价与触发事件！  
    var choiceContext = new ThrowingPlayerChoiceContext();  
    await PayMiracleCostIfNeeded(card, choiceContext, cardPlay);  
}  

/// <summary>  
/// 结算奇迹代价（已由 Hook.BeforeCardPlayed 自动调用；即使旧卡牌里保留了手动调用，因为有 _playRecords.Remove 保护，也绝不会重复扣血！）  
/// </summary>  
public static async Task PayMiracleCostIfNeeded(CardModel card, PlayerChoiceContext choiceContext, CardPlay cardPlay)  
{  
    if (card == null || card.Owner?.Creature == null) return;  

    // 取出并立刻销毁本次出牌记录（防止任何情况下的重复结算）  
    if (!_playRecords.TryGetValue(card, out var record))  
    {  
        // 如果是 0 费且未经过 SpendEnergy 记录（例如自动打出或首次打出 0 费），兜底判定一次  
        if (card.EnergyCost != null &&  
            Math.Max(0, card.EnergyCost.GetWithModifiers(CostModifiers.All)) == 0 &&  
            cardPlay.PlayIndex == 0 &&  
            !cardPlay.IsAutoPlay)  
        {  
            record = new MiraclePlayRecord { Deficit = 0, IsZeroCostMiracle = true };  
        }  
        else  
        {  
            return;  
        }  
    }  
    else  
    {  
        _playRecords.Remove(card);  
    }  

    int deficit = record.Deficit;  
    bool isZeroCost = record.IsZeroCostMiracle;  

    // 既没有透支能量，也不是 0 费奇迹 -> 说明是正常交费打出，未触发奇迹效果  
    if (deficit <= 0 && !isZeroCost)
    {
        return;
    }

    Creature playerCreature = card.Owner.Creature;  
    int hpLoss = 0;  

    // 1. 如果透支了能量（红光奇迹），计算并扣除生命值
    if (deficit > 0)
    {
        // 默认每点能量消耗 3 点生命；若卡牌实现了自定义接口，则取卡牌指定值
        int hpPerEnergy = card is ICustomMiracleCost customCost
            ? Math.Max(0, customCost.BaseMiracleHpPerEnergy)
            : 3;

        // 稀有遗物《西缪回忆录 (SemusMemoirs)》使每点透支能量的生命代价 -1（最低降至 0）
        if (hpPerEnergy > 0 && HasSemusMemoirs(card.Owner))
        {
            hpPerEnergy = Math.Max(0, hpPerEnergy - 1);
        }

        hpLoss = deficit * hpPerEnergy;

        // 代价减免至 0 时跳过扣血调用（避免触发 0 伤害受击），但仍照常计入奇迹触发与事件广播
        if (hpLoss > 0)
        {
            await CreatureCmd.Damage(
                choiceContext,
                playerCreature,
                hpLoss,
                ValueProp.Unblockable | ValueProp.Unpowered | ValueProp.Move,
                card,
                cardPlay
            );
        }
    }

    // 2. 记录“触发了一次奇迹效果”（无论是红光透支，还是 0 费金光，都算触发奇迹！）  
    _combatTrackers.GetOrCreateValue(playerCreature).Increment(playerCreature.CombatState);  

    // 3. 广播奇迹触发事件（供《天赐良机》《奇迹助力》等能力直接响应）  
    if (OnMiracleTriggered != null)  
    {  
        foreach (var handler in OnMiracleTriggered.GetInvocationList().Cast<Func<PlayerChoiceContext, CardModel, CardPlay, int, Task>>())  
        {  
            await handler(choiceContext, card, cardPlay, hpLoss);  
        }  
    }  
}  

private static bool HasSemusMemoirs(MegaCrit.Sts2.Core.Entities.Players.Player? player)  
{  
    if (player?.Relics == null) return false;  
    var relic = player.Relics.FirstOrDefault(r => r.GetType().Name == "SemusMemoirs");  
    if (relic != null)  
    {  
        AccessTools.Method(typeof(RelicModel), "Flash")?.Invoke(relic, null);  
        return true;  
    }  
    return false;  
}

}