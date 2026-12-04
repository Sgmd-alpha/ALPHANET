using System.Reflection;
using System.Runtime.CompilerServices;
using ALPHANET.Systems;
using ALPHANET.Tags;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Nodes.Cards;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;
using static ALPHANET.Cards.DelayedCastSystem;

namespace ALPHANET.Cards;

[RegisterCard(typeof(QuestCardPool))]
public sealed class EventDelayedCast : ModCardTemplate
{
    private const string StashedCardKey = "StashedCard";

    private int _lastRefundedTurnIndex = -1;
    private CardModel? _stashedCard;
    private ResourceInfo _stashedResources;
    private Creature? _stashedTarget;
    internal CardModel? StashedCard => _stashedCard;
    public override int MaxUpgradeLevel => 0;

    public EventDelayedCast()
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
        new StringVar(StashedCardKey, "无")
    ];

    protected override Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        return Task.CompletedTask;
    }

    internal bool HasRefundedOnTurn(int currentTurnIndex) => _lastRefundedTurnIndex == currentTurnIndex;

    internal void MarkRefundedOnTurn(int currentTurnIndex)
    {
        if (!IsMutable) return;
        AssertMutable();
        _lastRefundedTurnIndex = currentTurnIndex;
    }

    internal (CardModel? Card, ResourceInfo Resources, Creature? Target) SwapStashedCard(
        CardModel newClone,
        ResourceInfo newResources,
        Creature? newTarget)
    {
        var previous = (_stashedCard, _stashedResources, _stashedTarget);

        if (IsMutable)
        {
            AssertMutable();
            _stashedCard = newClone;
            _stashedResources = newResources;
            _stashedTarget = newTarget;

            if (DynamicVars.ContainsKey(StashedCardKey) && DynamicVars[StashedCardKey] is StringVar strVar)
            {
                strVar.StringValue = newClone.Title;
            }

            // 同步刷新手牌中《延迟施法》头顶的暂存预览小图
            DelayedCastPreviewSystem.RefreshForModel(this, animatePopIn: true);
        }

        return previous;
    }
}

/// <summary>
/// 延迟施法底层系统：负责回合首次耗能返还、手动出牌拦截暂存、延迟 AutoPlay 释放与幻影克隆清理
/// </summary>
[HarmonyPatch]
internal static class DelayedCastSystem
{
    private sealed class TurnCounter
    {
        public int Value;
    }
    internal static bool IsDelayedPhantomPlay(CardModel? card)
    {
        return card != null && PhantomPlays.TryGetValue(card, out _);
    }

    private sealed class PhantomPlayContext
    {
        public ResourceInfo SavedResources;
    }

    // 每个玩家当前的回合序号（支持回合中途抽上手、跨回合保留、额外回合，且防同回合弃回刷双倍）
    private static readonly ConditionalWeakTable<Player, TurnCounter> PlayerTurns = new();

    // 标记正在延迟释放的幻影克隆牌及其保存的 ResourceInfo（用于继承 X 费并在结束后强制移除）
    private static readonly ConditionalWeakTable<CardModel, PhantomPlayContext> PhantomPlays = new();
    // 追踪当前正在 AutoPlay 结算中的幻影牌（供选牌界面顶部提示横幅读取来源）
    private static readonly Stack<CardModel> ActivePhantomStack = new();

    internal static CardModel? ActivePhantomCard =>
        ActivePhantomStack.Count > 0 ? ActivePhantomStack.Peek() : null;
    // 记录暂存/幻影克隆牌对应的原始实体牌（供成长型卡牌回写状态，且防止克隆体误重置原牌）
    private static readonly ConditionalWeakTable<CardModel, CardModel> CloneToOriginalMap = new();

    internal static CardModel? GetOriginalSourceCard(CardModel? card)
    {
        if (card != null && CloneToOriginalMap.TryGetValue(card, out CardModel? original))
            return original;
        return null;
    }

    private static readonly MethodInfo? GetResultLocationMethod =
        AccessTools.Method(typeof(CardModel), "GetResultLocationForCardPlay");

    private static readonly FieldInfo? PlayerCombatStateOwnerField =
        FindPlayerField(typeof(PlayerCombatState));

    private static readonly PropertyInfo? PlayerCombatStateOwnerProp =
        FindPlayerProperty(typeof(PlayerCombatState));

    private static int GetCurrentTurnIndex(Player player)
    {
        return PlayerTurns.GetOrCreateValue(player).Value;
    }

    // 1. 每个玩家回合开始时递增回合序号（无论《延迟施法》此时在手牌还是抽牌堆都生效）
    [HarmonyPatch(typeof(Hook), nameof(Hook.BeforeSideTurnStart))]
    [HarmonyPostfix]
    public static void AdvancePlayerTurnIndex(CombatSide side, IReadOnlyList<Creature> participants)
    {
        if (side != CombatSide.Player || participants == null)
            return;

        foreach (Creature creature in participants)
        {
            if (creature.Player != null)
            {
                PlayerTurns.GetOrCreateValue(creature.Player).Value++;
            }
        }
    }

    // 2. 拦截能量扣除：玩家处于有效出牌阶段、手牌有《延迟施法》且本回合尚未返还时，立即返还等量能量
    [HarmonyPatch(typeof(PlayerCombatState), nameof(PlayerCombatState.LoseEnergy))]
    [HarmonyPrefix]
    public static void CaptureEnergyBeforeLose(PlayerCombatState __instance, out int __state)
    {
        __state = __instance.Energy;
    }

    [HarmonyPatch(typeof(PlayerCombatState), nameof(PlayerCombatState.LoseEnergy))]
    [HarmonyPostfix]
    public static void RefundFirstEnergySpendThisTurn(PlayerCombatState __instance, int __state)
    {
        int actualLost = __state - __instance.Energy;
        if (actualLost <= 0 || !CombatManager.Instance.IsInProgress)
            return;

        Player? player = ResolvePlayer(__instance);
        if (player == null)
            return;

        // 排除回合结束清空能量等非玩家操作阶段（沿用不休陀螺的阶段校验）
        if (!IsValidPlayPhase(player.PlayerCombatState!.Phase))
            return;

        TryTriggerEnergyRefund(player, actualLost);
    }

    // 3. 拦截手动出牌：改为暂存并触发上一张暂存牌；若是幻影克隆的延迟 AutoPlay，则注入其保存的 ResourceInfo
    [HarmonyPatch(typeof(CardModel), nameof(CardModel.OnPlayWrapper))]
    [HarmonyPrefix]
    public static bool InterceptOnPlayWrapper(
        CardModel __instance,
        PlayerChoiceContext choiceContext,
        Creature? target,
        bool isAutoPlay,
        ref ResourceInfo resources,
        ref bool skipCardPileVisuals,
        ref Task __result)
    {
        // 情况 A：延迟释放的幻影克隆牌 -> 注入保存的 ResourceInfo，并跳过牌堆等待与消散动画
        if (isAutoPlay)
        {
            if (PhantomPlays.TryGetValue(__instance, out PhantomPlayContext? phantom))
            {
                resources = phantom.SavedResources;
                skipCardPileVisuals = true;
            }
            return true;
        }

        // 情况 B：手动打出的牌 -> 检查手牌中是否存在《延迟施法》
        if (__instance is EventDelayedCast || __instance.Owner == null || __instance.CombatState == null)
            return true;

        CardPile hand = PileType.Hand.GetPile(__instance.Owner);
        EventDelayedCast? delayedCast = hand.Cards.OfType<EventDelayedCast>().FirstOrDefault();
        if (delayedCast == null)
            return true;

        int spentFromResources = ExtractEnergySpent(resources);
        if (spentFromResources > 0)
        {
            TryTriggerEnergyRefund(__instance.Owner, spentFromResources);
        }

        __result = HandleDelayedManualPlayAsync(
            __instance,
            choiceContext,
            target,
            resources,
            skipCardPileVisuals,
            delayedCast);

        return false;
    }

    // 4. 幻影克隆牌自动打出结算完毕后，强制将其落点设为 PileType.None（自动从战斗移除，不污染牌堆）
    [HarmonyPatch(typeof(Hook), nameof(Hook.ModifyCardPlayResultLocation))]
    [HarmonyPostfix]
    public static void ForcePhantomCardRemoval(CardModel card, ref CardLocation __result)
    {
        if (card != null && PhantomPlays.TryGetValue(card, out _))
        {
            __result.pileType = PileType.None;
        }
    }

    // 5. 幻影能力牌自动释放时，跳过原版飞行旋转动画（避免与 skipCardPileVisuals 冲突导致半空停顿）
    [HarmonyPatch(typeof(CardModel), "PlayPowerCardFlyVfx")]
    [HarmonyPrefix]
    public static bool SkipPowerFlyVfxForPhantom(CardModel __instance, ref Task __result)
    {
        if (PhantomPlays.TryGetValue(__instance, out _))
        {
            __result = Task.CompletedTask;
            return false;
        }
        return true;
    }

    // 6. 幻影牌触发多次打出时，跳过 AnimMultiCardPlay（避免快速打牌时内部 CustomScaledWait 抛出 TaskCanceledException）
    [HarmonyPatch(typeof(NCard), nameof(NCard.AnimMultiCardPlay))]
    [HarmonyPrefix]
    public static bool SkipMultiPlayAnimForPhantom(NCard __instance, ref Task __result)
    {
        if (__instance?.Model != null && PhantomPlays.TryGetValue(__instance.Model, out _))
        {
            __result = Task.CompletedTask;
            return false;
        }
        return true;
    }

    private static async Task HandleDelayedManualPlayAsync(
        CardModel playedCard,
        PlayerChoiceContext choiceContext,
        Creature? target,
        ResourceInfo resources,
        bool skipCardPileVisuals,
        EventDelayedCast delayedCast)
    {
        Player owner = playedCard.Owner!;
        ICombatState combatState = playedCard.CombatState!;

        choiceContext.PushModel(playedCard);
        try
        {
            await CombatManager.Instance.WaitForUnpause();
            await CardPileCmd.AddDuringManualCardPlay(playedCard);

            if (playedCard.CombatState == null || owner.Creature.IsDead)
                return;

            CardLocation resultLocation = GetCardResultLocation(playedCard, owner);
            CombatId? effectCombatId = CombatManager.Instance.BeginCardOrPotionEffect(owner);
            (CardModel? PreviousCard, ResourceInfo PreviousResources, Creature? PreviousTarget) previous = (null, default, null);
            bool costCleanedUp = false;

            try
            {
                // 0. 手动打出奇迹牌时即时结算奇迹代价与事件广播（红光扣血 / 金光计数，效果延迟一拍）
                if (playedCard.Tags != null && playedCard.Tags.Contains(ALPHANETTags.Miracle))
                {
                    CardPlay manualCardPlay = new CardPlay
                    {
                        Card = playedCard,
                        Player = owner,
                        Target = target,
                        ResultPile = resultLocation.pileType,
                        Resources = resources,
                        IsAutoPlay = false,
                        PlayIndex = 0,
                        PlayCount = 1
                    };

                    await MiracleSystem.PayMiracleCostIfNeeded(playedCard, choiceContext, manualCardPlay);

                    if (owner.Creature.IsDead || !CombatManager.Instance.IsInProgress)
                        return;
                }
                // 1. 生成战斗克隆并交换暂存槽（同时记录本次手动指定的目标）
                CardModel? stashedClone = CreateCombatClone(playedCard, owner, combatState);
                if (stashedClone != null)
                {
                    CloneToOriginalMap.Remove(stashedClone);
                    CloneToOriginalMap.Add(stashedClone, playedCard);
                    previous = delayedCast.SwapStashedCard(stashedClone, resources, target);
                }

                // 2. 将原牌移入正常归宿
                if (CombatManager.Instance.CurrentCombatId == effectCombatId &&
                    playedCard.Pile?.Type == PileType.Play)
                {
                    switch (resultLocation.pileType)
                    {
                        case PileType.None:
                            NCard? powerCardNode = NCard.FindOnTable(playedCard, PileType.Play)
                                ?? NCard.FindOnTable(playedCard);
                            await CardPileCmd.RemoveFromCombat(playedCard, skipVisuals: true);
                            DestroyCardNodesOnTable(playedCard, powerCardNode);
                            break;
                        case PileType.Exhaust:
                            await CardCmd.Exhaust(choiceContext, playedCard, causedByEthereal: false, skipCardPileVisuals);
                            break;
                        default:
                            await CardPileCmd.Add(playedCard, resultLocation.pileType, resultLocation.position, null, skipCardPileVisuals);
                            break;
                    }
                }

                playedCard.EnergyCost.AfterCardPlayedCleanup();
                costCleanedUp = true;

                // 3. 自动打出上一张暂存牌
                if (previous.PreviousCard != null &&
                    CombatManager.Instance.IsInProgress &&
                    !CombatManager.Instance.IsOverOrEnding &&
                    !owner.Creature.IsDead)
                {
                    // 让出一帧，避免刚触发的移牌 Tween 回调与紧接着弹出的选牌界面抢在同一帧初始化
                    await Task.Yield();
                    CardModel phantomCard = previous.PreviousCard;
                    PhantomPlays.Remove(phantomCard);
                    PhantomPlays.Add(phantomCard, new PhantomPlayContext
                    {
                        SavedResources = previous.PreviousResources
                    });

                    ActivePhantomStack.Push(phantomCard);
                    try
                    {
                        Creature? resolvedTarget = IsTargetStillValid(previous.PreviousTarget, combatState)
                            ? previous.PreviousTarget
                            : null;

                        await CardCmd.AutoPlay(choiceContext, phantomCard, resolvedTarget);
                    }
                    catch (OperationCanceledException)
                    {
                        // 快速打牌或战斗结束导致内部动画等待被取消时静默吞掉，避免击穿出牌协程与手牌动画
                    }
                    finally
                    {
                        if (ActivePhantomStack.Count > 0 && ReferenceEquals(ActivePhantomStack.Peek(), phantomCard))
                        {
                            ActivePhantomStack.Pop();
                        }

                        PhantomPlays.Remove(phantomCard);

                        NCard? phantomNode = NCard.FindOnTable(phantomCard, PileType.Play)
                            ?? NCard.FindOnTable(phantomCard);

                        if (phantomCard.Pile != null && !phantomCard.HasBeenRemovedFromState)
                        {
                            await CardPileCmd.RemoveFromCombat(phantomCard, skipVisuals: true);
                        }

                        DestroyCardNodesOnTable(phantomCard, phantomNode);
                    }
                }
            }
            finally
            {
                if (!costCleanedUp)
                {
                    playedCard.EnergyCost.AfterCardPlayedCleanup();
                }

                await CombatManager.Instance.EndCardOrPotionEffect(effectCombatId, owner);
            }

            await CombatManager.Instance.CheckForEmptyHand(effectCombatId, choiceContext, owner);
        }
        catch (OperationCanceledException)
        {
            // 防止战斗提前结束或外部取消等待时将未处理异常抛给外层补丁
        }
        finally
        {
            playedCard.CurrentTarget = null;
            playedCard.CurrentPlayIndex = 0;
            choiceContext.PopModel(playedCard);
        }
    }

    private static void TryTriggerEnergyRefund(Player player, int amount)
    {
        if (amount <= 0) return;

        int turnIndex = GetCurrentTurnIndex(player);
        CardPile hand = PileType.Hand.GetPile(player);
        EventDelayedCast? delayedCast = hand.Cards
            .OfType<EventDelayedCast>()
            .FirstOrDefault(c => !c.HasRefundedOnTurn(turnIndex));

        if (delayedCast == null)
            return;

        delayedCast.MarkRefundedOnTurn(turnIndex);
        TaskHelper.RunSafely(PlayerCmd.GainEnergy(amount, player));
    }

    private static CardLocation GetCardResultLocation(CardModel card, Player owner)
    {
        if (GetResultLocationMethod?.Invoke(card, null) is CardLocation loc)
            return loc;

        PileType fallbackPile = card.Type == CardType.Power
            ? PileType.None
            : (card.Keywords.Contains(CardKeyword.Exhaust) ? PileType.Exhaust : PileType.Discard);

        return new CardLocation
        {
            pileType = fallbackPile,
            player = owner,
            position = CardPilePosition.Bottom
        };
    }

    /// <summary>
    /// 创建一份已注册到当前 CombatState、且不占任何牌堆的独立克隆牌（保留升级与动态变量）
    /// </summary>
    private static CardModel? CreateCombatClone(CardModel source, Player owner, ICombatState combatState)
    {
        // 优先尝试 CombatState.CloneCard(CardModel)
        MethodInfo? cloneCardMethod = combatState.GetType().GetMethod(
            "CloneCard",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            [typeof(CardModel)],
            null);

        if (cloneCardMethod?.Invoke(combatState, [source]) is CardModel clonedByState &&
            !ReferenceEquals(clonedByState, source))
        {
            return clonedByState;
        }

        // 次选：调用 CombatState.CreateCard<T>(Player) 创建新实例并同步升级等级
        MethodInfo? createCardGeneric = combatState.GetType()
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m =>
                m.Name == "CreateCard" &&
                m.IsGenericMethodDefinition &&
                m.GetParameters().Length == 1 &&
                m.GetParameters()[0].ParameterType == typeof(Player));

        if (createCardGeneric != null)
        {
            CardModel? created = createCardGeneric
                .MakeGenericMethod(source.GetType())
                .Invoke(combatState, [owner]) as CardModel;

            if (created != null)
            {
                int targetUpgrade = source.CurrentUpgradeLevel;
                for (int i = 0; i < targetUpgrade; i++)
                {
                    CardCmd.Upgrade(created);
                }
                if (created is ComfortZone createdCz && source is ComfortZone sourceCz)
                {
                    createdCz.CopyGrowthFrom(sourceCz);
                }
                return created;
            }
        }

        return null;
    }

    private static int ExtractEnergySpent(ResourceInfo resources)
    {
        object boxed = resources;
        Type type = typeof(ResourceInfo);

        foreach (string name in new[] { "EnergySpent", "EnergyValue", "Energy" })
        {
            PropertyInfo? prop = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (prop?.GetValue(boxed) is int propInt) return propInt;
            if (prop?.GetValue(boxed) is decimal propDec) return (int)propDec;

            FieldInfo? field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field?.GetValue(boxed) is int fieldInt) return fieldInt;
            if (field?.GetValue(boxed) is decimal fieldDec) return (int)fieldDec;
        }

        return 0;
    }

    private static Player? ResolvePlayer(PlayerCombatState state)
    {
        if (PlayerCombatStateOwnerProp?.GetValue(state) is Player propPlayer)
            return propPlayer;

        if (PlayerCombatStateOwnerField?.GetValue(state) is Player fieldPlayer)
            return fieldPlayer;

        return null;
    }

    private static FieldInfo? FindPlayerField(Type type)
    {
        for (Type? cur = type; cur != null; cur = cur.BaseType)
        {
            foreach (FieldInfo field in cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (typeof(Player).IsAssignableFrom(field.FieldType))
                    return field;
            }
        }
        return null;
    }

    private static void DestroyCardNodesOnTable(CardModel card, NCard? capturedNode)
    {
        if (capturedNode != null && GodotObject.IsInstanceValid(capturedNode))
        {
            capturedNode.QueueFreeSafely();
        }

        // 仅再向 Play 区查一次，绝不递归扫描整个 NCombatRoom（避免误伤选牌界面或手牌容器里的 NCard）
        NCard? remainingPlayNode = NCard.FindOnTable(card, PileType.Play);
        if (remainingPlayNode != null &&
            !ReferenceEquals(remainingPlayNode, capturedNode) &&
            GodotObject.IsInstanceValid(remainingPlayNode))
        {
            remainingPlayNode.QueueFreeSafely();
        }
    }

    // private static void FreeMatchingNCardChildren(Node root, CardModel targetCard)
    // {
    //     foreach (Node child in root.GetChildren())
    //     {
    //         if (child is NCard nCard && ReferenceEquals(nCard.Model, targetCard))
    //         {
    //             if (GodotObject.IsInstanceValid(nCard))
    //             {
    //                 nCard.QueueFreeSafely();
    //             }
    //             continue;
    //         }

    //         if (child.GetChildCount() > 0)
    //         {
    //             FreeMatchingNCardChildren(child, targetCard);
    //         }
    //     }
    // }

    private static PropertyInfo? FindPlayerProperty(Type type)
    {
        for (Type? cur = type; cur != null; cur = cur.BaseType)
        {
            foreach (PropertyInfo prop in cur.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (prop.GetIndexParameters().Length == 0 && typeof(Player).IsAssignableFrom(prop.PropertyType))
                    return prop;
            }
        }
        return null;
    }
    private static bool IsTargetStillValid(Creature? target, ICombatState combatState)
    {
        return target != null &&
               !target.IsDead &&
               ReferenceEquals(target.CombatState, combatState);
    }

    private static bool IsValidPlayPhase(PlayerTurnPhase phase)
    {
        return (uint)(phase - 2) <= 2u;
    }


/// <summary>
/// 在手牌中的《延迟施法》正上方渲染暂存牌的微缩预览（子节点挂载，自动保持边平行）
/// </summary>
[HarmonyPatch]
internal static class DelayedCastPreviewSystem
{
    private const string PreviewHolderName = "ALPHANET_DelayedCastPreviewHolder";

    private static readonly Vector2 PreviewLocalOffset = new(0f, -335f);
    private static readonly Vector2 PreviewScale = new(0.6f, 0.6f);

    private static readonly MethodInfo? NCardCreateMethod = FindNCardCreateMethod();

    // 直接通过引用追踪当前挂在每个 NCard 上的预览容器，不依赖 Godot 节点名
    private static readonly ConditionalWeakTable<NCard, Control> ActiveHolders = new();

    [HarmonyPatch(typeof(NCard), nameof(NCard.UpdateVisuals), [typeof(PileType), typeof(CardPreviewMode)])]
    [HarmonyPostfix]
    public static void SyncPreviewOnUpdateVisuals(NCard __instance)
    {
        if (__instance?.Model is EventDelayedCast delayedCast)
        {
            SyncPreviewOnNode(__instance, delayedCast, animatePopIn: false);
        }
    }

    public static void RefreshForModel(EventDelayedCast delayedCast, bool animatePopIn)
    {
        if (delayedCast.Pile?.Type != PileType.Hand)
            return;

        NCard? hostNode = NCard.FindOnTable(delayedCast, PileType.Hand);
        if (hostNode != null && GodotObject.IsInstanceValid(hostNode))
        {
            SyncPreviewOnNode(hostNode, delayedCast, animatePopIn);
        }
    }

    private static void SyncPreviewOnNode(NCard hostNode, EventDelayedCast delayedCast, bool animatePopIn)
    {
        if (!GodotObject.IsInstanceValid(hostNode))
            return;

        CardModel? stashed = delayedCast.Pile?.Type == PileType.Hand ? delayedCast.StashedCard : null;

        ActiveHolders.TryGetValue(hostNode, out Control? existingHolder);
        if (existingHolder != null && !GodotObject.IsInstanceValid(existingHolder))
        {
            ActiveHolders.Remove(hostNode);
            existingHolder = null;
        }

        // 无暂存牌或已离开手牌：立刻摘除并销毁旧预览
        if (stashed == null)
        {
            ClearHolder(hostNode, existingHolder);
            return;
        }

        // 若头顶挂着的已经是同一张暂存牌，仅校准位置，不重建
        if (existingHolder != null)
        {
            NCard? existingPreview = existingHolder.GetChildren().OfType<NCard>().FirstOrDefault();
            if (existingPreview != null &&
                GodotObject.IsInstanceValid(existingPreview) &&
                ReferenceEquals(existingPreview.Model, stashed))
            {
                existingHolder.Position = PreviewLocalOffset;
                existingHolder.Rotation = 0f;
                return;
            }

            // 暂存牌已变更：先同步移出父节点再销毁，杜绝重名与重叠
            ClearHolder(hostNode, existingHolder);
        }

        NCard? previewCard = CreatePreviewNCard(stashed);
        if (previewCard == null)
            return;

        Control holder = new Control
        {
            Name = PreviewHolderName,
            Position = PreviewLocalOffset,
            Rotation = 0f,
            Scale = animatePopIn ? PreviewScale * 0.25f : PreviewScale,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            ZIndex = 0
        };

        previewCard.Position = Vector2.Zero;
        previewCard.Rotation = 0f;
        previewCard.Scale = Vector2.One;
        DisableInputRecursively(previewCard);

        holder.AddChild(previewCard);
        hostNode.AddChild(holder);
        ActiveHolders.Add(hostNode, holder);

        previewCard.UpdateVisuals(PileType.None, CardPreviewMode.Normal);
        DisableInputRecursively(previewCard);

        if (animatePopIn)
        {
            Tween tween = holder.CreateTween();
            tween.TweenProperty(holder, "scale", PreviewScale, 0.16)
                .SetTrans(Tween.TransitionType.Back)
                .SetEase(Tween.EaseType.Out);
        }
    }

    private static void ClearHolder(NCard hostNode, Control? holder)
    {
        ActiveHolders.Remove(hostNode);

        if (holder == null || !GodotObject.IsInstanceValid(holder))
            return;

        holder.Visible = false;
        if (holder.GetParent() == hostNode)
        {
            hostNode.RemoveChild(holder);
        }
        holder.QueueFreeSafely();
    }

    private static NCard? CreatePreviewNCard(CardModel cardModel)
    {
        if (NCardCreateMethod == null)
            return null;

        ParameterInfo[] parameters = NCardCreateMethod.GetParameters();
        object?[] args = new object?[parameters.Length];
        args[0] = cardModel;
        for (int i = 1; i < parameters.Length; i++)
        {
            args[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
        }

        return NCardCreateMethod.Invoke(null, args) as NCard;
    }

    private static MethodInfo? FindNCardCreateMethod()
    {
        return typeof(NCard)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.Name == "Create" && typeof(NCard).IsAssignableFrom(m.ReturnType))
            .Select(m => (Method: m, Params: m.GetParameters()))
            .Where(x => x.Params.Length >= 1 &&
                        x.Params[0].ParameterType == typeof(CardModel) &&
                        x.Params.Skip(1).All(p => p.HasDefaultValue))
            .OrderBy(x => x.Params.Length)
            .Select(x => x.Method)
            .FirstOrDefault();
    }

    private static void DisableInputRecursively(Node root)
    {
        root.SetProcessInput(false);
        root.SetProcessUnhandledInput(false);

        if (root is Control ctrl)
        {
            ctrl.MouseFilter = Control.MouseFilterEnum.Ignore;
            ctrl.FocusMode = Control.FocusModeEnum.None;
        }

        foreach (Node child in root.GetChildren())
        {
            DisableInputRecursively(child);
        }
    }
}
}

/// <summary>
/// 将延迟释放的幻影牌对应的 CardPlay.IsAutoPlay 改写为 false：
/// 既让佩尔之眼、虚空形态及各类打牌计数器按正常出牌计数，又不动 OnPlayWrapper 内部的自动出牌牌堆/动画路径。
/// </summary>
[HarmonyPatch]
internal static class DelayedCastCardPlayPatch
{
    private static readonly PropertyInfo? IsAutoPlayProp =
        typeof(CardPlay).GetProperty(
            nameof(CardPlay.IsAutoPlay),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly FieldInfo? IsAutoPlayBackingField =
        typeof(CardPlay).GetField(
            "<IsAutoPlay>k__BackingField",
            BindingFlags.Instance | BindingFlags.NonPublic);

    [HarmonyTargetMethods]
    public static IEnumerable<MethodBase> TargetMethods()
    {
        // 1. 钩子入口：在所有 BeforeCardPlayed 监听之前改写
        MethodInfo? beforeCardPlayed = AccessTools.Method(typeof(Hook), nameof(Hook.BeforeCardPlayed));
        if (beforeCardPlayed != null)
        {
            yield return beforeCardPlayed;
        }

        // 2. 战斗历史入口：覆盖 CombatHistory 中接收 CardPlay 的记录方法（如 CardPlayStarted / CardPlayFinished）
        Type? historyType = typeof(CombatManager)
            .GetProperty(nameof(CombatManager.History), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.PropertyType;

        if (historyType != null)
        {
            foreach (MethodInfo method in historyType.GetMethods(
                         BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (method.IsSpecialName || method.IsAbstract || method.IsGenericMethodDefinition)
                    continue;

                if (method.GetParameters().Any(p => p.ParameterType == typeof(CardPlay)))
                {
                    yield return method;
                }
            }
        }
    }

    [HarmonyPrefix]
    [HarmonyPriority(Priority.First)]
    public static void MarkPhantomCardPlayAsManual(object[] __args)
    {
        if (__args == null)
            return;

        for (int i = 0; i < __args.Length; i++)
        {
            if (__args[i] is CardPlay cardPlay &&
                cardPlay.IsAutoPlay &&
                DelayedCastSystem.IsDelayedPhantomPlay(cardPlay.Card))
            {
                SetIsAutoPlayFalse(cardPlay);
            }
        }
    }

    private static void SetIsAutoPlayFalse(CardPlay cardPlay)
    {
        if (IsAutoPlayProp?.CanWrite == true)
        {
            IsAutoPlayProp.SetValue(cardPlay, false);
        }
        else
        {
            IsAutoPlayBackingField?.SetValue(cardPlay, false);
        }
    }
}