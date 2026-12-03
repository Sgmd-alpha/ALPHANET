using ALPHANET.Patches;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.ValueProps;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;


namespace ALPHANET.Powers;

[RegisterPower]
public sealed class BMSDamageSubsidyPower : ModPowerTemplate, IPowerTopRightText
{
    private const string HealPctKey = "HealPct";
    private const string AccumulatedKey = "Accumulated";

    public override PowerType Type => PowerType.Buff;
    public override PowerStackType StackType => PowerStackType.Counter; // Amount 代表格挡倍率（1倍、2倍...）

    // 恢复百分比（不可叠加，只取已打出卡牌中的最高值：25 或 50）
    public decimal HealPercentage { get; set; } = 25m;

    // 本回合内已累计失去的生命值
    public int CurrentTurnHpLoss { get; private set; } = 0;

    // 结转到下回合初用于生成格挡的累计基数
    public int PendingNextTurnBlockBase { get; private set; } = 0;

    // 玩家回合内取本回合累计失血，回合结束后无缝衔接为待转化的下回合格挡基数
    private int ActiveAccumulatedHpLoss => CurrentTurnHpLoss > 0 ? CurrentTurnHpLoss : PendingNextTurnBlockBase;

    public string? TopRightCounterText =>
        CurrentTurnHpLoss > 0
            ? $"{CalculateHealAmount(CurrentTurnHpLoss)}/{CurrentTurnHpLoss}"
            : null;

    public override PowerAssetProfile AssetProfile => new(
        IconPath: $"{Entry.ResPath}/images/powers/{GetType().Name}.png",
        BigIconPath: $"{Entry.ResPath}/images/powers/{GetType().Name}.png"
    );

    protected override IEnumerable<DynamicVar> CanonicalVars =>
    [
        new DynamicVar(HealPctKey, 25m),
        new DynamicVar(AccumulatedKey, 0m)
    ];

    protected override IEnumerable<IHoverTip> AdditionalHoverTips =>
    [
    ];

    public void SyncDynamicVars()
    {
        if (DynamicVars.TryGetValue(HealPctKey, out var healVar))
        {
            healVar.BaseValue = HealPercentage;
        }
        if (DynamicVars.TryGetValue(AccumulatedKey, out var accVar))
        {
            accVar.BaseValue = ActiveAccumulatedHpLoss;
        }

        // 同步刷新能力图标上的 DisplayAmount 显示
        InvokeDisplayAmountChanged();
    }

    private int CalculateHealAmount(int hpLoss)
    {
        if (hpLoss <= 0)
            return 0;

        // 传统四舍五入 (AwayFromZero)：例如失血 3 点，25% -> 0.75 回 1；50% -> 1.5 回 2
        decimal rawHeal = hpLoss * (HealPercentage / 100m);
        return Math.Max(1, (int)Math.Round(rawHeal, MidpointRounding.AwayFromZero));
    }

    // =========================================================================
    // 1. 监听玩家在“自己的回合”失去生命值，实时累计
    // =========================================================================
    public override Task AfterDamageReceived(
        PlayerChoiceContext choiceContext,
        Creature target,
        DamageResult result,
        ValueProp props,
        Creature? dealer,
        CardModel? cardSource)
    {
        if (target != Owner || result == null || result.UnblockedDamage <= 0)
            return Task.CompletedTask;

        // 严格判定：必须是在“你的回合”内失去的生命值才累计
        if (CombatState != null && CombatState.CurrentSide == Owner.Side)
        {
            CurrentTurnHpLoss += result.UnblockedDamage;
            Flash();
            SyncDynamicVars();
        }

        return Task.CompletedTask;
    }

    // =========================================================================
    // 2. 你的回合结束时：恢复累计值 25% / 50% 的生命（不可叠加），并锁存下回合格挡基数
    // =========================================================================
    public override async Task AfterSideTurnEnd(PlayerChoiceContext choiceContext, CombatSide side, IEnumerable<Creature> participants)
    {
        if (side != Owner.Side)
            return;

        PendingNextTurnBlockBase = CurrentTurnHpLoss;
        CurrentTurnHpLoss = 0;
        SyncDynamicVars();

        if (PendingNextTurnBlockBase > 0 && Owner.IsAlive)
        {
            int healAmount = CalculateHealAmount(PendingNextTurnBlockBase);

            Flash();
            await CreatureCmd.Heal(Owner, healAmount);
        }
    }

    // =========================================================================
    // 3. 回合切换时兜底刷新一次显示（对齐 PaleBlueDotPower）
    // =========================================================================
    public override Task AfterSideTurnStart(CombatSide side, IReadOnlyList<Creature> participants, ICombatState combatState)
    {
        if (participants.Contains(Owner))
        {
            SyncDynamicVars();
        }

        return Task.CompletedTask;
    }

    // =========================================================================
    // 4. 你的下回合开始时（在旧格挡清空后）：获得等同于累计值 Amount 倍的格挡
    // =========================================================================
    public override async Task AfterPlayerTurnStart(PlayerChoiceContext choiceContext, Player player)
    {
        if (player?.Creature != Owner)
            return;

        if (PendingNextTurnBlockBase > 0 && Amount > 0m && Owner.IsAlive)
        {
            decimal totalBlock = PendingNextTurnBlockBase * Amount;
            PendingNextTurnBlockBase = 0;
            SyncDynamicVars();

            Flash();
            await CreatureCmd.GainBlock(Owner, totalBlock, ValueProp.Unpowered, null);
        }
        else
        {
            PendingNextTurnBlockBase = 0;
            SyncDynamicVars();
        }
    }
}