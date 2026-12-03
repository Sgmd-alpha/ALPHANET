using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Gold;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Extensions;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;
using MegaCrit.Sts2.Core.Models.CardPools;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Runs;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Events;

[RegisterActEvent(typeof(Glory))]
public sealed class SpireDaily : ModEventTemplate
{
    private const string PsychGoldKey = "PsychGold";
    private const string AlchemyGoldKey = "AlchemyGold";
    private const string HeadlineUpgradeCountKey = "HeadlineUpgradeCount";
    private const string CurseKey = "Curse";
    private const int HeadlineCount = 6;
    private const string InnerVoiceKey = "InnerVoice";

    public override EventAssetProfile AssetProfile => new(
        InitialPortraitPath: $"{Entry.ResPath}/images/events/{GetType().Name}.png"
    );

    protected override IEnumerable<DynamicVar> CanonicalVars =>
    [
        new DynamicVar(PsychGoldKey, 100m),
        // 138 ~ 166 金币：中值 152，浮动 ±14
        new DynamicVar(AlchemyGoldKey, 152m),
        new DynamicVar(HeadlineUpgradeCountKey, 5m),
        new StringVar(CurseKey, ModelDb.Card<Doubt>().Title),
        new StringVar(InnerVoiceKey)
    ];

    // 所有玩家至少拥有 100 金币
    public override bool IsAllowed(IRunState runState) =>
        runState.Players.All(p => p.Gold >= DynamicVars[PsychGoldKey].BaseValue);

    public override void CalculateVars()
    {
        DynamicVars[AlchemyGoldKey].BaseValue += Math.Round((decimal)Rng.NextFloat(-14f, 14f));
    }

    protected override IReadOnlyList<EventOption> GenerateInitialOptions()
    {
        List<EventOption> options = [];

        // 选项一：查看心理专栏（金币不足时加锁兜底）
        if (Owner!.Gold >= DynamicVars[PsychGoldKey].BaseValue)
        {
            bool hasPrismaticGem = Owner.Relics.Any(r => r is PrismaticGem);
            if (hasPrismaticGem)
            {
                options.Add(new EventOption(
                    this,
                    ReadPsychologyColumn,
                    InitialOptionKey("PSYCHOLOGY_PRISMATIC"),
                    HoverTipFactory.FromRelic<PrismaticGem>()
                ));
            }
            else
            {
                options.Add(new EventOption(
                    this,
                    ReadPsychologyColumn,
                    InitialOptionKey("PSYCHOLOGY")
                ));
            }
        }
        else
        {
            options.Add(new EventOption(
                this,
                null,
                InitialOptionKey("PSYCHOLOGY_LOCKED")
            ));
        }

        // 选项二：查看炼金术教程（必须有可降级的牌才能选择）
        if (Owner.Deck.Cards.Any(c => c.IsUpgraded))
        {
            options.Add(new EventOption(
                this,
                ReadAlchemyTutorial,
                InitialOptionKey("ALCHEMY")
            ));
        }
        else
        {
            options.Add(new EventOption(
                this,
                null,
                InitialOptionKey("ALCHEMY_LOCKED")
            ));
        }

        // 选项三：查看今日头条
        options.Add(new EventOption(
            this,
            ReadHeadlines,
            InitialOptionKey("HEADLINES"),
            HoverTipFactory.FromCard<Doubt>()
        ));

        return options;
    }

    // 选项一：查看心理专栏 - 消耗 100 金币，任选一张普通/罕见/稀有牌（有棱彩宝石则开放全角色卡池）
    private async Task ReadPsychologyColumn()
    {
        await PlayerCmd.LoseGold(DynamicVars[PsychGoldKey].BaseValue, Owner!, GoldLossType.Spent);

        bool hasPrismaticGem = Owner!.Relics.Any(r => r is PrismaticGem);
        IEnumerable<CardPoolModel> pools = hasPrismaticGem
            ? ModelDb.AllCharacters.Select(c => c.CardPool)
            : [Owner.Character.CardPool];

        List<CardCreationResult> cards = pools
            .SelectMany(pool => pool.GetUnlockedCards(Owner.UnlockState, Owner.RunState.CardMultiplayerConstraint))
            .Where(c => c.Rarity is CardRarity.Common or CardRarity.Uncommon or CardRarity.Rare)
            .DistinctBy(c => c.Id)
            .OrderBy(c => c.Pool.Id.Entry)
            .ThenBy(c => c.Rarity)
            .ThenBy(c => c.Id.Entry)
            .Select(c => new CardCreationResult(Owner.RunState.CreateCard(c, Owner)))
            .ToList();

        CardSelectorPrefs prefs = new CardSelectorPrefs(
            L10NLookup($"{Id.Entry}.pages.PSYCHOLOGY.selectionScreenPrompt"),
            1
        );
        await SelectCardsToAddToDeckFromGrid(cards, prefs);

        string voiceKey = Owner.Character switch
        {
            Ironclad => "IRONCLAD",
            Silent => "SILENT",
            Regent => "REGENT",
            Necrobinder => "NECROBINDER",
            Defect => "DEFECT",
            Fool => "FOOL",
            ALPHANET.Characters.ALPHANETCharacter => "ALPHANET",
            _ => "OTHER"
        };

        ((StringVar)DynamicVars[InnerVoiceKey]).StringValue =
            L10NLookup($"{Id.Entry}.pages.PSYCHOLOGY_VOICES.{voiceKey}").GetFormattedText();

        SetEventFinished(PageDescription("PSYCHOLOGY_DONE"));
    }

    // 选项二：查看炼金术教程 - 获得 138~166 金币，按优先级随机降级一张“最不重要”的牌
    private async Task ReadAlchemyTutorial()
    {
        await PlayerCmd.GainGold(DynamicVars[AlchemyGoldKey].BaseValue, Owner!);

        List<CardModel> upgradedCards = Owner!.Deck.Cards.Where(c => c.IsUpgraded).ToList();
        if (upgradedCards.Count > 0)
        {
            int minTier = upgradedCards.Min(c => GetDowngradePriority(c, Owner));
            List<CardModel> candidates = upgradedCards
                .Where(c => GetDowngradePriority(c, Owner) == minTier)
                .ToList();

            CardModel? target = Rng.NextItem(candidates);
            if (target != null)
            {
                CardCmd.Downgrade(target);
                CardCmd.Preview(target);
                await Cmd.CustomScaledWait(0.5f, 1.2f);
            }
        }

        SetEventFinished(PageDescription("ALCHEMIST"));
    }

    // 选项三：查看今日头条 - 加入 1 张疑虑，随机升级 5 张牌，并随机展示 6 条头条之一
    private async Task ReadHeadlines()
    {
        CardModel doubt = Owner!.RunState.CreateCard<Doubt>(Owner);
        await CardPileCmd.Add(doubt, PileType.Deck);

        List<CardModel> upgradable = Owner.Deck.Cards.Where(c => c.IsUpgradable).ToList();
        int upgradeCount = DynamicVars[HeadlineUpgradeCountKey].IntValue;
        List<CardModel> toUpgrade = Enumerable.Range(0, upgradable.Count)
            .ToList()
            .StableShuffle(Rng)
            .Take(upgradeCount)
            .Select(i => upgradable[i])
            .ToList();

        foreach (CardModel card in toUpgrade)
        {
            CardCmd.Upgrade(card);
            CardCmd.Preview(card);
        }
        if (toUpgrade.Count > 0)
        {
            await Cmd.CustomScaledWait(0.5f, 1.2f);
        }

        int headlineIndex = Rng.NextInt(HeadlineCount);
        SetEventFinished(PageDescription($"HEADLINE_{headlineIndex}"));
    }

    /// <summary>
    /// 降级优先级（数值越小越优先被降级）。
    /// </summary>
    private static int GetDowngradePriority(CardModel card, Player owner)
    {
        // 0~1：基础打击+与防御+（未附魔优先于已附魔）
        if (card.Rarity == CardRarity.Basic && IsBasicStrikeOrDefend(card))
        {
            return card.Enchantment == null ? 0 : 1;
        }

        bool isOwnPool = card.Pool == owner.Character.CardPool;
        bool isColorless = card.Pool == ModelDb.CardPool<ColorlessCardPool>();

        // 2~4：本角色普通 / 罕见 / 稀有
        if (isOwnPool)
        {
            switch (card.Rarity)
            {
                case CardRarity.Common: return 2;
                case CardRarity.Uncommon: return 3;
                case CardRarity.Rare: return 4;
            }
        }

        // 5~7：其他角色普通 / 罕见 / 稀有
        if (!isOwnPool && !isColorless)
        {
            switch (card.Rarity)
            {
                case CardRarity.Common: return 5;
                case CardRarity.Uncommon: return 6;
                case CardRarity.Rare: return 7;
            }
        }

        // 8~10：无色普通 / 罕见 / 稀有
        if (isColorless)
        {
            switch (card.Rarity)
            {
                case CardRarity.Common: return 8;
                case CardRarity.Uncommon: return 9;
                case CardRarity.Rare: return 10;
            }
        }

        // 11~12：事件牌 / 先古牌
        if (card.Rarity == CardRarity.Event) return 11;
        if (card.Rarity == CardRarity.Ancient) return 12;

        // 13 兜底：其余非打击/防御的基础牌（如痛击+、中和+、电球+）或特殊牌，防止按钮解锁却无牌可降
        return 13;
    }

    private static bool IsBasicStrikeOrDefend(CardModel card) =>
        card.Tags.Contains(CardTag.Strike) || card.Tags.Contains(CardTag.Defend);
}