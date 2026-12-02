using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Events;

[RegisterActEvent(typeof(Overgrowth))]
public sealed class ProteinPlatter : ModEventTemplate
{
    private const string TasteGoldKey = "TasteGold";
    private const string TasteHpKey = "TasteHp";
    private const string RefuseMaxHpKey = "RefuseMaxHp";
    private const string PotionKey = "Potion";

    public override EventAssetProfile AssetProfile => new(
        //InitialPortraitPath: "res://images/events/battleworn_dummy.png"
        InitialPortraitPath: $"{Entry.ResPath}/images/events/{GetType().Name}.png"
    );

    protected override IEnumerable<DynamicVar> CanonicalVars =>
    [
        // 189 ~ 223 金币
        new DynamicVar(TasteGoldKey, 206m),
        new DamageVar(TasteHpKey, 25m, ValueProp.Unblockable | ValueProp.Unpowered),
        new DynamicVar(RefuseMaxHpKey, 5m),
        new StringVar(PotionKey, ModelDb.Potion<FairyInABottle>().Title.GetFormattedText())
    ];

    public override bool IsAllowed(IRunState runState) => true;

    public override void CalculateVars()
    {
        DynamicVars[TasteGoldKey].BaseValue += Math.Round((decimal)Rng.NextFloat(-17f, 17f));
    }

    protected override IReadOnlyList<EventOption> GenerateInitialOptions() =>
    [
        new EventOption(
            this,
            Taste,
            InitialOptionKey("TASTE")
        ).ThatDoesDamage(DynamicVars[TasteHpKey].BaseValue),

        new EventOption(
            this,
            Feast,
            InitialOptionKey("FEAST"),
            HoverTipFactory.FromPotion(ModelDb.Potion<FairyInABottle>())
        ),

        new EventOption(
            this,
            Refuse,
            InitialOptionKey("REFUSE")
        )
    ];

    // 选项一：浅尝辄止 - 失去25点生命值，获得189-223金币
    private async Task Taste()
    {
        await CreatureCmd.Damage(
            new ThrowingPlayerChoiceContext(),
            Owner!.Creature,
            DynamicVars[TasteHpKey].BaseValue,
            ValueProp.Unblockable | ValueProp.Unpowered,
            null,
            null
        );
        await PlayerCmd.GainGold(DynamicVars[TasteGoldKey].BaseValue, Owner!);

        SetEventFinished(L10NLookup($"{Id.Entry}.pages.TASTE.description"));
    }

    // 选项二：大快朵颐 - 生命值变为1，获得瓶中精灵
    private async Task Feast()
    {
        int hpToLose = Math.Max(0, Owner!.Creature.CurrentHp - 1);
        if (hpToLose > 0)
        {
            await CreatureCmd.Damage(
                new ThrowingPlayerChoiceContext(),
                Owner.Creature,
                hpToLose,
                ValueProp.Unblockable | ValueProp.Unpowered,
                null,
                null
            );
        }

        await RewardsCmd.OfferCustom(Owner, [
            new PotionReward(ModelDb.Potion<FairyInABottle>().ToMutable(), Owner)
        ]);

        SetEventFinished(L10NLookup($"{Id.Entry}.pages.FEAST.description"));
    }

    // 选项三：拒绝 - 获得5点最大生命
    private async Task Refuse()
    {
        await CreatureCmd.GainMaxHp(Owner!.Creature, DynamicVars[RefuseMaxHpKey].BaseValue);
        SetEventFinished(L10NLookup($"{Id.Entry}.pages.REFUSE.description"));
    }
}