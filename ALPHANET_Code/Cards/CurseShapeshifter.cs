using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.CardPools;
using STS2RitsuLib.Interop.AutoRegistration;
using STS2RitsuLib.Scaffolding.Content;

namespace ALPHANET.Cards;

[RegisterCard(typeof(CurseCardPool))]
public sealed class CurseShapeshifter : ModCardTemplate
{
    public override int MaxUpgradeLevel => 0;
    private bool _hasTransformed;

    public CurseShapeshifter()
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

    protected override Task OnPlay(PlayerChoiceContext choiceContext, CardPlay cardPlay)
    {
        return Task.CompletedTask;
    }

    public override async Task AfterCardDrawn(PlayerChoiceContext choiceContext, CardModel card, bool fromHandDraw)
    {
        if (_hasTransformed || Pile?.Type != PileType.Hand || Owner == null || CombatState == null)
            return;

        // 必须是持有者抽到的牌，且排除《变形牌》自己刚被抽上手的那一次
        if (card.Owner != Owner || ReferenceEquals(card, this))
            return;

        _hasTransformed = true;

        CardModel? copy = CreateCardCopy(card, Owner, CombatState);
        if (copy != null)
        {
            await CardCmd.Transform(this, copy);
        }
    }

    /// <summary>
    /// 生成目标卡牌的战斗复制品（保留升级等级与战斗内临时改动，且不占用原牌所在牌堆）
    /// </summary>
    private static CardModel? CreateCardCopy(CardModel source, Player owner, ICombatState combatState)
    {
        // 优先使用 CombatState.CloneCard，完整保留升级、附魔与战斗内成长数值
        MethodInfo? cloneMethod = combatState.GetType().GetMethod(
            "CloneCard",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            [typeof(CardModel)],
            null);

        if (cloneMethod?.Invoke(combatState, [source]) is CardModel cloned &&
            !ReferenceEquals(cloned, source))
        {
            return cloned;
        }

        // 兜底：通过 CombatState.CreateCard<T> 创建新实例并同步升级等级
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
                for (int i = 0; i < source.CurrentUpgradeLevel; i++)
                {
                    CardCmd.Upgrade(created);
                }
                return created;
            }
        }

        return null;
    }
}