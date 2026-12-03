using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Models.Powers;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Cards;

[RegisterCard(typeof(CurseCardPool))]
public sealed class CurseMisprint : ModCardTemplate
{
    public override int MaxUpgradeLevel => 0;
    private const string MinStrengthKey = "MinStrength";
    private const string MaxStrengthKey = "MaxStrength";

    private static readonly int[] FullRange = [-2, -1, 1, 2, 3];
    private static readonly int[] NonNegativeRange = [1, 2, 3];

    private sealed class CombatRollState
    {
        public WeakReference<ICombatState>? CombatRef;
        public bool LastWasNegative;

        public bool WasLastRollNegative(ICombatState combat)
        {
            return CombatRef != null &&
                   CombatRef.TryGetTarget(out ICombatState? recorded) &&
                   ReferenceEquals(recorded, combat) &&
                   LastWasNegative;
        }

        public void Record(ICombatState combat, int delta)
        {
            if (CombatRef == null ||
                !CombatRef.TryGetTarget(out ICombatState? recorded) ||
                !ReferenceEquals(recorded, combat))
            {
                CombatRef = new WeakReference<ICombatState>(combat);
            }

            LastWasNegative = delta < 0;
        }
    }

    // 绑定到角色与当前战斗：即使同时持有两张《错印牌》，也保证不会连续两次扣除力量
    private static readonly ConditionalWeakTable<Creature, CombatRollState> RollStates = new();

    public CurseMisprint()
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
        new DynamicVar(MinStrengthKey, -2m),
        new DynamicVar(MaxStrengthKey, 3m)
    ];

    protected override IEnumerable<IHoverTip> AdditionalHoverTips =>
    [
        HoverTipFactory.FromPower<StrengthPower>()
    ];

    protected override Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// 玩家回合结束（自动弃牌结算之后）：若此牌仍被保留在手牌中，则随机结算力量变动
    /// </summary>
    public override async Task AfterSideTurnEnd(
        PlayerChoiceContext choiceContext,
        CombatSide side,
        IEnumerable<Creature> participants)
    {
        if (side != CombatSide.Player ||
            Pile?.Type != PileType.Hand ||
            Owner == null ||
            CombatState == null)
        {
            return;
        }

        Creature creature = Owner.Creature;
        if (creature.IsDead || !participants.Contains(creature))
            return;

        CombatRollState state = RollStates.GetOrCreateValue(creature);
        int[] pool = state.WasLastRollNegative(CombatState) ? NonNegativeRange : FullRange;

        // 优先使用战斗种子随机数
        int index = Owner.RunState?.Rng?.CombatCardSelection?.NextInt(pool.Length)
            ?? Random.Shared.Next(pool.Length);
        int delta = pool[index];

        state.Record(CombatState, delta);

        if (delta == 0)
            return;

        await PowerCmd.Apply<StrengthPower>(choiceContext, creature, delta, creature, this);
    }
}