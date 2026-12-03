using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;

namespace ALPHANET.Patches;

public interface IPowerTopRightText
{
    string? TopRightCounterText { get; }
}

/// <summary>
/// 为实现 IPowerTopRightText 的能力在图标右上角渲染辅助角标（如 "4/12"），保留右下角原版层数显示
/// </summary>
[HarmonyPatch]
internal static class PowerTopRightCounterPatch
{
    private const string TopRightNodeName = "ALPHANET_TopRightCounterLabel";

    // 微调区：若进游戏后右上角数字略偏高/偏低/偏左，只改这个偏移量即可
    private static readonly Vector2 TopRightOffset = new(6f, -22f);

    private static readonly Type? NPowerType = AccessTools.AllTypes()
        .FirstOrDefault(t => t.Name == "NPower" && t.Namespace != null && t.Namespace.StartsWith("MegaCrit.Sts2"));

    private static readonly PropertyInfo? ModelProp = NPowerType?.GetProperty(
        "Model", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly FieldInfo? ModelField = NPowerType?
        .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        .FirstOrDefault(f => typeof(PowerModel).IsAssignableFrom(f.FieldType));

    private static readonly FieldInfo? AmountLabelField = NPowerType?
        .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        .FirstOrDefault(f =>
            typeof(Control).IsAssignableFrom(f.FieldType) &&
            (f.Name.Contains("amount", StringComparison.OrdinalIgnoreCase) ||
             f.Name.Contains("label", StringComparison.OrdinalIgnoreCase)));

    [HarmonyPrepare]
    public static bool Prepare() => NPowerType != null;

    [HarmonyTargetMethods]
    public static IEnumerable<MethodBase> TargetMethods()
    {
        if (NPowerType == null)
            yield break;

        // 挂载在 NPower 初始化及所有刷新数值/外观的方法上
        string[] candidateNames =
        [
            "_Ready",
            "RefreshAmount",
            "RefreshCounter",
            "UpdateAmount",
            "UpdateVisuals",
            "OnDisplayAmountChanged",
            "Reload"
        ];

        foreach (MethodInfo method in NPowerType.GetMethods(
                     BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (method.IsSpecialName || method.IsAbstract)
                continue;

            if (candidateNames.Contains(method.Name) ||
                method.Name.Contains("Amount", StringComparison.OrdinalIgnoreCase))
            {
                yield return method;
            }
        }
    }

    [HarmonyPostfix]
    public static void SyncTopRightLabel(object __instance)
    {
        if (__instance is not Control nPower || !GodotObject.IsInstanceValid(nPower))
            return;

        PowerModel? model = ResolveModel(__instance);
        string? topRightText = (model as IPowerTopRightText)?.TopRightCounterText;

        Control? topLabel = nPower.GetNodeOrNull<Control>(TopRightNodeName);

        if (string.IsNullOrEmpty(topRightText))
        {
            if (topLabel != null && GodotObject.IsInstanceValid(topLabel))
            {
                topLabel.Visible = false;
            }
            return;
        }

        if (topLabel == null || !GodotObject.IsInstanceValid(topLabel))
        {
            Control? sourceLabel = FindAmountLabel(nPower);
            if (sourceLabel == null)
                return;

            // 直接克隆原版右下角数字节点，自动继承原版字体、字号与黑色描边
            topLabel = sourceLabel.Duplicate() as Control;
            if (topLabel == null)
                return;

            topLabel.Name = TopRightNodeName;
            topLabel.MouseFilter = Control.MouseFilterEnum.Ignore;
            topLabel.FocusMode = Control.FocusModeEnum.None;
            topLabel.ZIndex = sourceLabel.ZIndex;

            // 将位置上移到图标右上角
            topLabel.Position = sourceLabel.Position + TopRightOffset;
            topLabel.OffsetTop = sourceLabel.OffsetTop + TopRightOffset.Y;
            topLabel.OffsetBottom = sourceLabel.OffsetBottom + TopRightOffset.Y;
            topLabel.OffsetLeft = sourceLabel.OffsetLeft + TopRightOffset.X;
            topLabel.OffsetRight = sourceLabel.OffsetRight + TopRightOffset.X;

            Control parent = sourceLabel.GetParent() as Control ?? nPower;
            parent.AddChild(topLabel);
        }

        topLabel.Visible = true;
        SetLabelText(topLabel, topRightText);
    }

    private static PowerModel? ResolveModel(object nPower)
    {
        if (ModelProp?.GetValue(nPower) is PowerModel propModel)
            return propModel;

        if (ModelField?.GetValue(nPower) is PowerModel fieldModel)
            return fieldModel;

        return null;
    }

    private static Control? FindAmountLabel(Control nPower)
    {
        if (AmountLabelField?.GetValue(nPower) is Control fieldLabel && GodotObject.IsInstanceValid(fieldLabel))
            return fieldLabel;

        return FindFirstTextNode(nPower);
    }

    private static Control? FindFirstTextNode(Node root)
    {
        foreach (Node child in root.GetChildren())
        {
            if (child.Name == TopRightNodeName)
                continue;

            if (child is Label or RichTextLabel)
                return (Control)child;

            if (child.GetChildCount() > 0)
            {
                Control? found = FindFirstTextNode(child);
                if (found != null)
                    return found;
            }
        }
        return null;
    }

    private static void SetLabelText(Control labelNode, string text)
    {
        // 兼容 STS2 的 MegaLabel.SetTextAutoSize，避免文字被裁剪
        MethodInfo? setAutoSize = labelNode.GetType().GetMethod(
            "SetTextAutoSize",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            [typeof(string)],
            null);

        if (setAutoSize != null)
        {
            setAutoSize.Invoke(labelNode, [text]);
            return;
        }

        if (labelNode is Label label)
        {
            label.Text = text;
        }
        else if (labelNode is RichTextLabel rtl)
        {
            rtl.Text = text;
        }
    }
}