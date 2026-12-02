using ALPHANET.Cards;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Extensions;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;
using MegaCrit.Sts2.Core.Runs;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Events;

[RegisterActEvent(typeof(Hive))]
public sealed class EigenonDownloader : ModEventTemplate
{
    private const string CardBKey = "CardB";
    private const string CardSKey = "CardS";
    private const string CardVKey = "CardV";
    private const string CardHKey = "CardH";
    private const string CardTKey = "CardT";
    private const string CardRKey = "CardR";

    public override EventAssetProfile AssetProfile => new(
        InitialPortraitPath: $"{Entry.ResPath}/images/events/{GetType().Name}.png"
    );

    protected override IEnumerable<DynamicVar> CanonicalVars =>
    [
        new StringVar(CardBKey, ModelDb.Card<EventTheRollingYangtze>().Title),
        new StringVar(CardSKey, ModelDb.Card<EventOnslaught>().Title),
        new StringVar(CardVKey, ModelDb.Card<EventPeaceOfMind>().Title),
        new StringVar(CardHKey, ModelDb.Card<EventPsychicDrive>().Title),
        new StringVar(CardTKey, ModelDb.Card<EventDelayedCast>().Title),
        new StringVar(CardRKey, ModelDb.Card<EventRainPassesFlowersFell>().Title)
    ];

    // 仅在第二幕（二层）出现
    public override bool IsAllowed(IRunState runState) => runState.CurrentActIndex == 1;

    protected override IReadOnlyList<EventOption> GenerateInitialOptions()
    {
        List<EventOption> allOptions =
        [
            new EventOption(this, ChooseB, InitialOptionKey("ARCH_B"), HoverTipFactory.FromCard<EventTheRollingYangtze>()),
            new EventOption(this, ChooseS, InitialOptionKey("ARCH_S"), HoverTipFactory.FromCard<EventOnslaught>()),
            new EventOption(this, ChooseV, InitialOptionKey("ARCH_V"), HoverTipFactory.FromCard<EventPeaceOfMind>()),
            new EventOption(this, ChooseH, InitialOptionKey("ARCH_H"), HoverTipFactory.FromCard<EventPsychicDrive>()),
            new EventOption(this, ChooseT, InitialOptionKey("ARCH_T"), HoverTipFactory.FromCard<EventDelayedCast>()),
            new EventOption(this, ChooseR, InitialOptionKey("ARCH_R"), HoverTipFactory.FromCard<EventRainPassesFlowersFell>())
        ];

        List<EventOption> selected = Enumerable.Range(0, allOptions.Count)
            .ToList()
            .StableShuffle(Rng)
            .Take(4)
            .Select(i => allOptions[i])
            .ToList();

        // 固定追加“跳过”选项在最下方
        selected.Add(new EventOption(this, Skip, InitialOptionKey("SKIP")));

        return selected;
    }

    private Task Skip()
    {
        SetEventFinished(L10NLookup($"{Id.Entry}.pages.SKIP.description"));
        return Task.CompletedTask;
    }

    private Task ChooseB() => DownloadUnit<EventTheRollingYangtze>();
    private Task ChooseS() => DownloadUnit<EventOnslaught>();
    private Task ChooseV() => DownloadUnit<EventPeaceOfMind>();
    private Task ChooseH() => DownloadUnit<EventPsychicDrive>();
    private Task ChooseT() => DownloadUnit<EventDelayedCast>();
    private Task ChooseR() => DownloadUnit<EventRainPassesFlowersFell>();

    private async Task DownloadUnit<TCard>() where TCard : CardModel
    {
        CardModel card = Owner!.RunState.CreateCard<TCard>(Owner);
        CardCmd.PreviewCardPileAdd(await CardPileCmd.Add(card, PileType.Deck));

        SetEventFinished(L10NLookup($"{Id.Entry}.pages.DONE.description"));
    }
}