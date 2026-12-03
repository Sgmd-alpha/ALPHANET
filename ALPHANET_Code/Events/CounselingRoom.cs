using ALPHANET.Cards;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Runs;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Events;

[RegisterActEvent(typeof(Hive))]
public sealed class CounselingRoom : ModEventTemplate
{
    private const string TissueGoldKey = "TissueGold";
    private const string ImitaterGoldKey = "ImitaterGold";
    private const string PhotoGoldKey = "PhotoGold";
    private const string OneRazorGoldKey = "OneRazorGold";
    private const string TwoRazorsGoldKey = "TwoRazorsGold";

    private const string ClumsyKey = "Clumsy";
    private const string ShapeshifterKey = "Shapeshifter";
    private const string MisprintKey = "Misprint";
    private const string RazorKey = "Razor";

    public override EventAssetProfile AssetProfile => new(
        InitialPortraitPath: $"{Entry.ResPath}/images/events/{GetType().Name}.png"
    );

    protected override IEnumerable<DynamicVar> CanonicalVars =>
    [
        new DynamicVar(TissueGoldKey, 35m),
        new DynamicVar(ImitaterGoldKey, 75m),
        new DynamicVar(PhotoGoldKey, 90m),
        new DynamicVar(OneRazorGoldKey, 135m),
        new DynamicVar(TwoRazorsGoldKey, 300m),
        new StringVar(ClumsyKey, ModelDb.Card<Clumsy>().Title),
        new StringVar(ShapeshifterKey, ModelDb.Card<CurseShapeshifter>().Title),
        new StringVar(MisprintKey, ModelDb.Card<CurseMisprint>().Title),
        new StringVar(RazorKey, ModelDb.Card<CurseRazor>().Title)
    ];

    // 仅在第二幕（二层）出现，且仿照 MorphicGrove 确保每名玩家至少有 1 张可变化的牌
    public override bool IsAllowed(IRunState runState) =>
        runState.Players.All(p => p.Deck.Cards.Any(c => c.IsTransformable));

    protected override IReadOnlyList<EventOption> GenerateInitialOptions() =>
    [
        new EventOption(
            this,
            PickTissue,
            InitialOptionKey("TISSUE"),
            [HoverTipFactory.Static(StaticHoverTip.Transform), HoverTipFactory.FromCard<Clumsy>()]
        ),
        new EventOption(
            this,
            PickImitaterToy,
            InitialOptionKey("IMITATER_TOY"),
            HoverTipFactory.FromCard<CurseShapeshifter>()
        ),
        new EventOption(
            this,
            PickWidePhoto,
            InitialOptionKey("WIDE_PHOTO"),
            HoverTipFactory.FromCard<CurseMisprint>()
        ),
        new EventOption(
            this,
            PickOneRazor,
            InitialOptionKey("ONE_RAZOR"),
            HoverTipFactory.FromCard<CurseRazor>()
        ),
        new EventOption(
            this,
            PickTwoRazors,
            InitialOptionKey("TWO_RAZORS"),
            HoverTipFactory.FromCard<CurseRazor>()
        )
    ];

    // 选项一：餐巾纸 - 将1张牌变化为笨拙，获得35金币
    private async Task PickTissue()
    {
        List<CardModel> selected = (await CardSelectCmd.FromDeckForTransformation(
            prefs: new CardSelectorPrefs(CardSelectorPrefs.TransformSelectionPrompt, 1),
            player: Owner!
        )).ToList();

        foreach (CardModel card in selected)
        {
            CardModel clumsy = Owner!.RunState.CreateCard<Clumsy>(Owner);
            await CardCmd.Transform(card, clumsy, CardPreviewStyle.EventLayout);
        }

        await PlayerCmd.GainGold(DynamicVars[TissueGoldKey].BaseValue, Owner!);
        SetEventFinished(PageDescription("TISSUE"));
    }

    // 选项二：“变身茄子”玩具 - 加入1张变形牌，获得75金币
    private Task PickImitaterToy() =>
        AddCurseAndGainGold<CurseShapeshifter>(1, ImitaterGoldKey, "IMITATER_TOY");

    // 选项三：“宽体晋京”照片 - 加入1张错印牌，获得90金币
    private Task PickWidePhoto() =>
        AddCurseAndGainGold<CurseMisprint>(1, PhotoGoldKey, "WIDE_PHOTO");

    // 选项四：诡异的刀片 - 加入1张刀片牌，获得135金币
    private Task PickOneRazor() =>
        AddCurseAndGainGold<CurseRazor>(1, OneRazorGoldKey, "ONE_RAZOR");

    // 选项五：两个诡异的刀片 - 加入2张刀片牌，获得300金币
    private Task PickTwoRazors() =>
        AddCurseAndGainGold<CurseRazor>(2, TwoRazorsGoldKey, "TWO_RAZORS");

    private async Task AddCurseAndGainGold<TCurse>(int count, string goldKey, string pageKey)
        where TCurse : CardModel
    {
        for (int i = 0; i < count; i++)
        {
            CardModel curse = Owner!.RunState.CreateCard<TCurse>(Owner);
            await CardPileCmd.Add(curse, PileType.Deck);
        }

        await PlayerCmd.GainGold(DynamicVars[goldKey].BaseValue, Owner!);
        SetEventFinished(PageDescription(pageKey));
    }
}