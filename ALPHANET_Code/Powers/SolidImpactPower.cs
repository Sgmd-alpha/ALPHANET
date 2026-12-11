using ALPHANET.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.ValueProps;
using STS2RitsuLib.Interop.AutoRegistration;

namespace ALPHANET.Powers;

[RegisterPower]
public sealed class SolidImpactPower : PowerModel
{
    public bool Triggered { get; set; }
    public override PowerType Type => PowerType.None;
    public override PowerStackType StackType => PowerStackType.Counter;
    protected override bool IsVisibleInternal => false;

    public override decimal ModifyHpLostAfterOstyLate(
        Creature target,
        decimal amount,
        ValueProp props,
        Creature? dealer,
        CardModel? cardSource,
        DamagePreviewTiming timing)
    {
        // 若挂在玩家身上用 dealer != Owner；若挂在敌人身上改为 target != Owner
        if (dealer != Owner)
            return amount;

        if (cardSource is not SolidImpact || !props.IsPoweredAttack())
            return amount;

        // 可选：如果希望敌人的“缓冲(Buffer)”能正常挡住这次攻击，保留这两行；
        // 如果希望连缓冲都一并击穿，删掉这两行即可
        if (target.HasPower<BufferPower>())
            return amount;

        if (amount < Amount)
        {
            if (timing == DamagePreviewTiming.None)
            {
                Triggered = true;
            }

            return Amount;
        }

        return amount;
    }
}