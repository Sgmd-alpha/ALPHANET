using System.Reflection;
using System.Text.RegularExpressions;
using ALPHANET.Cards;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;

namespace ALPHANET.Patches;

/// <summary>
/// 当《延迟施法》自动打出暂存牌并弹出选牌界面时，挂载“TCS架构温馨提示”来源横幅（含卡牌模型与动词着色）。
/// </summary>
[HarmonyPatch]
internal static class DelayedCastOverlaySelectionBannerPatch
{
    private const string BannerNodeName = "ALPHANET_DelayedCastSelectionBanner";

    // =========================================================================
    // 外观微调区：进游戏后如需微调位置、卡图大小或区域宽高，只改这里即可
    // =========================================================================
    private const float BannerBottomOffset = 42f; // 底部模式：距屏幕底边的距离（刚好留在原版底栏文字上方）
    private const float BannerTopOffset = 116f;   // 顶部模式：仅用于手牌选牌，避免遮挡底部手牌
    private const float BannerAreaHeight = 268f;  // 整体横幅容器高度

    private const float CardPreviewScale = 0.52f;
    private static readonly Vector2 CardSlotSize = new(172f, 228f);
    private const float TextMaxWidth = 840f;

    // 字号保持不变
    private const int HeaderFontSize = 20;
    private const int SourceFontSize = 22;
    private const int EffectFontSize = 36;

    // 动词着色配色：消耗-红，抽取-绿，选择/放置/移动等-蓝
    private const string ExhaustRedHex = "#ff5c5c";
    private const string DrawGreenHex = "#5cff7a";
    private const string ActionBlueHex = "#5cc8ff";

    private static readonly MethodInfo? NCardCreateMethod = FindNCardCreateMethod();

    // 匹配顺序：1.已有BBCode标签(原样保留或转译) -> 2.牌堆名词(防误染色) -> 3.消耗类(红) -> 4.抽取类(绿) -> 5.放置/选择类(蓝)
    private static readonly Regex VerbHighlightRegex = new(
        @"(?<tag>\[[^\]]+\])" +
        @"|(?<pile>抽牌堆顶?|弃牌堆|消耗堆)" +
        @"|(?<red>消耗|移除|摧毁)" +
        @"|(?<green>抽至手牌|抽到手牌|抽入手牌|抽取|抽牌|抽)" +
        @"|(?<blue>放入手牌|加入手牌|拿回手牌|放回手牌|移至手牌|放回|放入|放到|放置|置于|移至|加入|拿回|选择|丢弃|弃置|保留|升级)",
        RegexOptions.Compiled);

    private static readonly Regex StripBbcodeRegex = new(@"\[[^\]]+\]", RegexOptions.Compiled);

    /// <summary>
    /// 在选牌界面节点树中定位并隐藏官方原生提示语节点，返回本次被隐藏的节点列表（供常驻 UI 选完后恢复）
    /// </summary>
    internal static List<CanvasItem> HideOfficialPromptNodes(Node searchRoot, string rawPromptText)
    {
        List<CanvasItem> hidden = [];
        string targetPlain = NormalizePlainText(rawPromptText);
        if (string.IsNullOrEmpty(targetPlain) || !GodotObject.IsInstanceValid(searchRoot))
            return hidden;

        CollectAndHidePromptNodes(searchRoot, searchRoot, targetPlain, hidden);
        return hidden;
    }

    private sealed class PeekBoolAccessor
    {
        public required object Target;
        public PropertyInfo? Property;
        public FieldInfo? Field;

        public bool IsPeeking()
        {
            if (Target is GodotObject go && !GodotObject.IsInstanceValid(go))
                return false;

            if (Property?.GetValue(Target) is bool propVal)
                return propVal;

            if (Field?.GetValue(Target) is bool fieldVal)
                return fieldVal;

            return false;
        }
    }

    private static void BindPeekVisibilitySync(
        Control host,
        Control banner,
        List<CanvasItem> hiddenOfficialPrompts)
    {
        SceneTree? tree = banner.GetTree() ?? host.GetTree();
        if (tree == null)
            return;

        PeekBoolAccessor? peekAccessor = FindPeekBoolAccessor(host);
        List<CanvasItem> candidateCards = [];
        bool deferredRescanDone = false;
        bool lastPeeking = false;

        Action? onProcessFrame = null;
        onProcessFrame = () =>
        {
            if (!GodotObject.IsInstanceValid(host) || !GodotObject.IsInstanceValid(banner))
            {
                if (GodotObject.IsInstanceValid(tree))
                {
                    tree.ProcessFrame -= onProcessFrame;
                }
                return;
            }

            // 兜底：部分节点在 Ready 下一帧才初始化完成，延后补查一次
            if (!deferredRescanDone && peekAccessor == null && candidateCards.Count == 0)
            {
                deferredRescanDone = true;
                peekAccessor = FindPeekBoolAccessor(host);
                if (peekAccessor == null)
                {
                    CollectCandidateCards(host, candidateCards);
                }
            }

            bool isPeeking = EvaluateIsPeeking(host, peekAccessor, candidateCards);

            if (banner.Visible == isPeeking)
            {
                banner.Visible = !isPeeking;
            }

            // 取消 Peek 返回选牌界面时，防止原版逻辑把底部官方提示语重新设为 Visible = true
            if (!isPeeking && (lastPeeking || hiddenOfficialPrompts.Any(p => GodotObject.IsInstanceValid(p) && p.Visible)))
            {
                foreach (CanvasItem prompt in hiddenOfficialPrompts)
                {
                    if (GodotObject.IsInstanceValid(prompt) && prompt.Visible)
                    {
                        prompt.Visible = false;
                    }
                }
            }

            lastPeeking = isPeeking;
        };

        tree.ProcessFrame += onProcessFrame;
        banner.TreeExiting += () =>
        {
            if (GodotObject.IsInstanceValid(tree))
            {
                tree.ProcessFrame -= onProcessFrame;
            }
        };
    }

    private static bool EvaluateIsPeeking(
        Control host,
        PeekBoolAccessor? peekAccessor,
        List<CanvasItem> candidateCards)
    {
        if (peekAccessor != null)
            return peekAccessor.IsPeeking();

        // 回退方案：当选牌界面里的待选卡牌全部被隐藏/透明化时，判定为处于 Peek 查看手牌状态
        if (candidateCards.Count == 0)
            return false;

        bool hasValidCard = false;
        foreach (CanvasItem card in candidateCards)
        {
            if (!GodotObject.IsInstanceValid(card))
                continue;

            hasValidCard = true;
            if (IsEffectivelyVisibleWithin(card, host))
                return false;
        }

        return hasValidCard;
    }

    private static PeekBoolAccessor? FindPeekBoolAccessor(Control host)
    {
        // 1. 先查选牌界面自身是否有 IsPeeking 字段/属性
        PeekBoolAccessor? onHost = TryCreatePeekAccessor(host);
        if (onHost != null)
            return onHost;

        // 2. 在选牌界面子树中查找 NPeekButton 等 Peek 节点
        Node? peekNode = FindPeekNodeRecursive(host);
        if (peekNode != null)
        {
            PeekBoolAccessor? accessor = TryCreatePeekAccessor(peekNode);
            if (accessor != null)
                return accessor;
        }

        // 3. 若眼睛按钮挂在父级叠加层（NOverlayStack）下，补查一次同级节点
        if (host.GetParent() is Node parent && GodotObject.IsInstanceValid(parent))
        {
            foreach (Node sibling in parent.GetChildren())
            {
                if (ReferenceEquals(sibling, host))
                    continue;

                if (IsPeekNode(sibling))
                {
                    PeekBoolAccessor? accessor = TryCreatePeekAccessor(sibling);
                    if (accessor != null)
                        return accessor;
                }
            }
        }

        return null;
    }

    private static Node? FindPeekNodeRecursive(Node root)
    {
        foreach (Node child in root.GetChildren())
        {
            if (child.Name == BannerNodeName || child is NCard)
                continue;

            if (IsPeekNode(child))
                return child;

            if (child.GetChildCount() > 0)
            {
                Node? found = FindPeekNodeRecursive(child);
                if (found != null)
                    return found;
            }
        }

        return null;
    }

    private static bool IsPeekNode(Node node)
    {
        return node.GetType().Name.Contains("Peek", StringComparison.OrdinalIgnoreCase) ||
               node.Name.ToString().Contains("Peek", StringComparison.OrdinalIgnoreCase);
    }

    private static PeekBoolAccessor? TryCreatePeekAccessor(object target)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        string[] candidateNames = ["IsPeeking", "_isPeeking", "Peeking", "_peeking"];

        for (Type? t = target.GetType(); t != null && t != typeof(object); t = t.BaseType)
        {
            foreach (string name in candidateNames)
            {
                PropertyInfo? prop = t.GetProperty(name, flags | BindingFlags.DeclaredOnly);
                if (prop != null && prop.PropertyType == typeof(bool) && prop.GetIndexParameters().Length == 0)
                {
                    return new PeekBoolAccessor { Target = target, Property = prop };
                }

                FieldInfo? field = t.GetField(name, flags | BindingFlags.DeclaredOnly);
                if (field != null && field.FieldType == typeof(bool))
                {
                    return new PeekBoolAccessor { Target = target, Field = field };
                }
            }
        }

        if (target is BaseButton btn && btn.ToggleMode)
        {
            PropertyInfo? pressedProp = typeof(BaseButton).GetProperty(nameof(BaseButton.ButtonPressed));
            if (pressedProp != null)
            {
                return new PeekBoolAccessor { Target = btn, Property = pressedProp };
            }
        }

        return null;
    }

    private static void CollectCandidateCards(Node root, List<CanvasItem> results)
    {
        foreach (Node child in root.GetChildren())
        {
            if (child.Name == BannerNodeName || IsPeekNode(child))
                continue;

            if (child is NCard card)
            {
                results.Add(card);
                continue;
            }

            if (child.GetChildCount() > 0)
            {
                CollectCandidateCards(child, results);
            }
        }
    }

    private static bool IsEffectivelyVisibleWithin(CanvasItem item, Node stopAt)
    {
        if (!item.IsVisibleInTree())
            return false;

        for (Node? cur = item; cur != null && !ReferenceEquals(cur, stopAt); cur = cur.GetParent())
        {
            if (cur is CanvasItem ci && (!ci.Visible || ci.Modulate.A <= 0.05f))
                return false;
        }

        return true;
    }

    private static void CollectAndHidePromptNodes(
        Node root,
        Node current,
        string targetPlain,
        List<CanvasItem> hidden)
    {
        if (!GodotObject.IsInstanceValid(current))
            return;

        // 跳过 TCS 自己的横幅与所有卡牌节点，避免误隐藏卡牌说明
        if (current.Name == BannerNodeName || current is NCard)
            return;

        if (IsMatchingPromptNode(current, targetPlain) && current is Control promptCtrl)
        {
            // 若外层是一个不含按钮和卡牌的纯文字背景条（如半透明黑底），直接隐藏该背景容器
            CanvasItem targetToHide = ResolveHideTarget(root, promptCtrl);
            if (targetToHide.Visible)
            {
                targetToHide.Visible = false;
                hidden.Add(targetToHide);
            }
            return;
        }

        foreach (Node child in current.GetChildren())
        {
            CollectAndHidePromptNodes(root, child, targetPlain, hidden);
        }
    }

    private static bool IsMatchingPromptNode(Node node, string targetPlain)
    {
        if (node is RichTextLabel rtl)
        {
            return NormalizePlainText(rtl.GetParsedText()) == targetPlain ||
                   NormalizePlainText(rtl.Text) == targetPlain;
        }

        if (node is Label lbl)
        {
            return NormalizePlainText(lbl.Text) == targetPlain;
        }

        return false;
    }

    private static CanvasItem ResolveHideTarget(Node root, Control promptCtrl)
    {
        if (promptCtrl.GetParent() is Control parent &&
            !ReferenceEquals(parent, root) &&
            parent is PanelContainer or MarginContainer or ColorRect or TextureRect or NinePatchRect &&
            !ContainsInteractiveOrCard(parent))
        {
            return parent;
        }

        return promptCtrl;
    }

    private static bool ContainsInteractiveOrCard(Node node)
    {
        foreach (Node child in node.GetChildren())
        {
            if (child is BaseButton or NCard || ContainsInteractiveOrCard(child))
                return true;
        }
        return false;
    }

    private static string NormalizePlainText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        return StripBbcodeRegex.Replace(text, string.Empty).Trim();
    }

    [HarmonyTargetMethods]
    public static IEnumerable<MethodBase> TargetMethods()
    {
        // 1. 战斗牌堆选牌界面（CardSelectCmd.FromCombatPile）
        foreach (MethodInfo m in typeof(NCombatPileCardSelectScreen)
                     .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                     .Where(m => m.Name == "Create" && typeof(Control).IsAssignableFrom(m.ReturnType)))
        {
            yield return m;
        }

        // 2. 简单网格选牌界面（CardSelectCmd.FromSimpleGrid / FromSimpleGridForRewards）
        foreach (MethodInfo m in typeof(NSimpleCardSelectScreen)
                     .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                     .Where(m => m.Name == "Create" && typeof(Control).IsAssignableFrom(m.ReturnType)))
        {
            yield return m;
        }

        // 3. 三选一选牌界面（CardSelectCmd.FromChooseACardScreen）
        foreach (MethodInfo m in typeof(NChooseACardSelectionScreen)
                     .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                     .Where(m => m.Name == "ShowScreen" && typeof(Control).IsAssignableFrom(m.ReturnType)))
        {
            yield return m;
        }
    }

    [HarmonyPostfix]
    public static void AttachBannerToSelectionScreen(Control? __result, object[] __args)
    {
        CardModel? sourceCard = DelayedCastSystem.ActivePhantomCard;
        if (sourceCard == null || __result == null || !GodotObject.IsInstanceValid(__result))
            return;

        string promptText = ExtractPromptText(__args);
        bool placeAtBottom = __result is not NChooseACardSelectionScreen; // 三选一界面放在顶部，其他界面放在底部

        if (__result.IsNodeReady())
        {
            BuildAndAttachBanner(__result, sourceCard, promptText, placeAtBottom);
        }
        else
        {
            __result.Ready += () => BuildAndAttachBanner(__result, sourceCard, promptText, placeAtBottom);
        }
    }

    internal static Control? BuildAndAttachBanner(
        Control host,
        CardModel sourceCard,
        string rawPromptText,
        bool placeAtBottom)
    {
        if (!GodotObject.IsInstanceValid(host))
            return null;

        // 避免重复挂载
        Control? oldBanner = host.GetNodeOrNull<Control>(BannerNodeName);
        if (oldBanner != null && GodotObject.IsInstanceValid(oldBanner))
        {
            oldBanner.GetParent()?.RemoveChild(oldBanner);
            oldBanner.QueueFreeSafely();
        }

        // 外层居中容器：牌堆/网格选牌锚定在底部红色区域，手牌选牌锚定在顶部避免挡手牌
        CenterContainer wrapper = new CenterContainer
        {
            Name = BannerNodeName,
            AnchorLeft = 0f,
            AnchorRight = 1f,
            AnchorTop = placeAtBottom ? 1f : 0f,
            AnchorBottom = placeAtBottom ? 1f : 0f,
            OffsetTop = placeAtBottom ? -(BannerBottomOffset + BannerAreaHeight) : BannerTopOffset,
            OffsetBottom = placeAtBottom ? -BannerBottomOffset : BannerTopOffset + BannerAreaHeight,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            ZIndex = 50
        };

        // 半透明深蓝底板 + TCS 科技感浅蓝细边框
        StyleBoxFlat panelStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.08f, 0.13f, 0.90f),
            BorderColor = new Color(0.36f, 0.80f, 1.0f, 0.82f),
            BorderWidthLeft = 2,
            BorderWidthTop = 2,
            BorderWidthRight = 2,
            BorderWidthBottom = 2,
            CornerRadiusTopLeft = 14,
            CornerRadiusTopRight = 14,
            CornerRadiusBottomLeft = 14,
            CornerRadiusBottomRight = 14,
            ContentMarginLeft = 28,
            ContentMarginRight = 36,
            ContentMarginTop = 18,
            ContentMarginBottom = 18,
            ShadowColor = new Color(0f, 0f, 0f, 0.55f),
            ShadowSize = 12
        };

        PanelContainer panel = new PanelContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None
        };
        panel.AddThemeStyleboxOverride("panel", panelStyle);

        HBoxContainer row = new HBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None
        };
        row.AddThemeConstantOverride("separation", 30);

        // 左侧：放大后的来源卡牌模型预览槽
        Control cardSlot = new Control
        {
            CustomMinimumSize = CardSlotSize,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            ClipContents = false
        };

        NCard? previewCard = CreatePreviewNCard(sourceCard);
        if (previewCard != null)
        {
            previewCard.Position = CardSlotSize * 0.5f;
            previewCard.Rotation = 0f;
            previewCard.Scale = new Vector2(CardPreviewScale, CardPreviewScale);
            DisableInputRecursively(previewCard);
            cardSlot.AddChild(previewCard);
        }

        // 右侧：三行提示（拉大行距匹配放大后的整体区域，字号不变，统一使用常规字体不切换粗体字库）
        VBoxContainer textColumn = new VBoxContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None
        };
        textColumn.AddThemeConstantOverride("separation", 18);

        Font? normalFont = ResolveNormalGameFont(host, previewCard);

        string safeTitle = EscapeBbcode(sourceCard.Title);
        string effectBbcode = string.IsNullOrWhiteSpace(rawPromptText)
            ? $"[color={ActionBlueHex}]选择[/color]卡牌"
            : FormatPromptWithVerbColors(rawPromptText);

        textColumn.AddChild(CreateStyledLine(
            "[color=#66e0ff]TCS架构温馨提示：[/color]",
            HeaderFontSize,
            normalFont));

        textColumn.AddChild(CreateStyledLine(
            $"[color=#d0dce8]选牌界面来源：[/color][color=#ffd166]{safeTitle}[/color]",
            SourceFontSize,
            normalFont));

        textColumn.AddChild(CreateStyledLine(
            $"[color=#ffffff]效果：[/color]{effectBbcode}",
            EffectFontSize,
            normalFont));

        row.AddChild(cardSlot);
        row.AddChild(textColumn);
        panel.AddChild(row);
        wrapper.AddChild(panel);
        host.AddChild(wrapper);

        if (previewCard != null && GodotObject.IsInstanceValid(previewCard))
        {
            previewCard.UpdateVisuals(PileType.None, CardPreviewMode.Normal);
            DisableInputRecursively(previewCard);

            if (normalFont == null)
            {
                Font? cardFont = ResolveNormalGameFont(previewCard, null);
                if (cardFont != null)
                {
                    foreach (RichTextLabel rtl in textColumn.GetChildren().OfType<RichTextLabel>())
                    {
                        ApplyUniformFont(rtl, cardFont);
                    }
                }
            }
        }
        // 挂载完 TCS 横幅后，隐藏原版底栏官方提示语，并绑定 Peek（查看手牌）显隐同步
        if (placeAtBottom)
        {
            List<CanvasItem> hiddenPrompts = HideOfficialPromptNodes(host, rawPromptText);
            BindPeekVisibilitySync(host, wrapper, hiddenPrompts);
        }

        return wrapper;
    }

    internal static string ExtractPromptText(object[]? args)
    {
        if (args == null)
            return string.Empty;

        foreach (object? arg in args)
        {
            if (arg is CardSelectorPrefs prefs)
            {
                return ExtractPromptFromPrefs(prefs);
            }
        }

        return string.Empty;
    }

    internal static string ExtractPromptFromPrefs(CardSelectorPrefs prefs)
    {
        object boxed = prefs;
        Type type = typeof(CardSelectorPrefs);

        object? promptObj =
            type.GetProperty("Prompt", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(boxed) ??
            type.GetField("Prompt", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(boxed);

        if (promptObj == null)
        {
            PropertyInfo? locProp = type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(p => p.PropertyType == typeof(LocString) && p.GetIndexParameters().Length == 0);
            promptObj = locProp?.GetValue(boxed);
        }

        if (promptObj == null)
        {
            FieldInfo? locField = type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(f => f.FieldType == typeof(LocString));
            promptObj = locField?.GetValue(boxed);
        }

        if (promptObj is LocString locString)
        {
            return ResolveLocString(locString);
        }

        return promptObj?.ToString() ?? string.Empty;
    }

    private static string ResolveLocString(LocString locString)
    {
        Type locType = typeof(LocString);
        foreach (string methodName in new[] { "GetFormattedText", "GetRawText" })
        {
            MethodInfo? method = locType.GetMethod(
                methodName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                Type.EmptyTypes,
                null);

            if (method?.Invoke(locString, null) is string text && !string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return locString.ToString() ?? string.Empty;
    }

    private static string FormatPromptWithVerbColors(string rawText)
    {
        return VerbHighlightRegex.Replace(rawText, match =>
        {
            if (match.Groups["tag"].Success)
            {
                return NormalizeSts2BbcodeTag(match.Value);
            }

            if (match.Groups["pile"].Success)
            {
                return match.Value;
            }

            if (match.Groups["red"].Success)
            {
                return $"[color={ExhaustRedHex}]{match.Value}[/color]";
            }

            if (match.Groups["green"].Success)
            {
                return $"[color={DrawGreenHex}]{match.Value}[/color]";
            }

            if (match.Groups["blue"].Success)
            {
                return $"[color={ActionBlueHex}]{match.Value}[/color]";
            }

            return match.Value;
        });
    }

    /// <summary>
    /// 将 STS2 专用的 [gold]/[red]/[blue]/[green] 标签转译为 Godot 原生 [color=...] 标签，并过滤 [b] 防止切字体
    /// </summary>
    private static string NormalizeSts2BbcodeTag(string tag)
    {
        return tag.ToLowerInvariant() switch
        {
            "[gold]" => "[color=#ffd166]",
            "[red]" => $"[color={ExhaustRedHex}]",
            "[green]" => $"[color={DrawGreenHex}]",
            "[blue]" => $"[color={ActionBlueHex}]",
            "[/gold]" or "[/red]" or "[/green]" or "[/blue]" => "[/color]",
            "[b]" or "[/b]" => string.Empty,
            _ => tag
        };
    }

    private static string EscapeBbcode(string text)
    {
        return text.Replace("[", "[lb]");
    }

    private static RichTextLabel CreateStyledLine(string bbcodeText, int fontSize, Font? normalFont)
    {
        RichTextLabel label = new RichTextLabel
        {
            BbcodeEnabled = true,
            FitContent = true,
            ScrollActive = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            CustomMinimumSize = new Vector2(TextMaxWidth, 0f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            Text = bbcodeText
        };

        ApplyUniformFont(label, normalFont);

        label.AddThemeFontSizeOverride("normal_font_size", fontSize);
        label.AddThemeFontSizeOverride("bold_font_size", fontSize);
        label.AddThemeConstantOverride("outline_size", 5);
        label.AddThemeColorOverride("font_outline_color", Colors.Black);

        return label;
    }

    private static void ApplyUniformFont(RichTextLabel label, Font? font)
    {
        if (font != null)
        {
            label.AddThemeFontOverride("normal_font", font);
            label.AddThemeFontOverride("bold_font", font);
            label.AddThemeFontOverride("italics_font", font);
            label.AddThemeFontOverride("bold_italics_font", font);
        }
    }

    private static Font? ResolveNormalGameFont(Node? primaryRoot, Node? secondaryRoot)
    {
        Font? font = FindNormalFontRecursive(primaryRoot);
        if (font != null)
            return font;

        font = FindNormalFontRecursive(secondaryRoot);
        if (font != null)
            return font;

        if (NCombatRoom.Instance != null && GodotObject.IsInstanceValid(NCombatRoom.Instance))
        {
            return FindNormalFontRecursive(NCombatRoom.Instance);
        }

        return null;
    }

    private static Font? FindNormalFontRecursive(Node? root)
    {
        if (root == null || !GodotObject.IsInstanceValid(root))
            return null;

        if (root is RichTextLabel rtl)
        {
            Font? n = rtl.GetThemeFont("normal_font");
            if (n != null)
                return n;
        }
        else if (root is Label lbl)
        {
            Font? f = lbl.GetThemeFont("font");
            if (f != null)
                return f;
        }

        foreach (Node child in root.GetChildren())
        {
            Font? found = FindNormalFontRecursive(child);
            if (found != null)
                return found;
        }

        return null;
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

/// <summary>
/// 同步支持手牌内选牌（CardSelectCmd.FromHand / FromHandForDiscard / FromHandForUpgrade），并在选完后自动清除横幅
/// </summary>
[HarmonyPatch]
internal static class DelayedCastHandSelectionBannerPatch
{
    // 记录被延迟施法压制过的常驻官方手牌提示节点，仅在下一次正常手牌选牌开始前恢复
    private static readonly HashSet<CanvasItem> SuppressedOfficialPrompts = [];

    [HarmonyTargetMethods]
    public static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (MethodInfo m in typeof(NPlayerHand)
                     .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                     .Where(m => m.Name == "SelectCards" && typeof(Task).IsAssignableFrom(m.ReturnType)))
        {
            yield return m;
        }
    }

    [HarmonyPrefix]
    public static void RestorePromptsBeforeNormalHandSelection()
    {
        if (DelayedCastSystem.ActivePhantomCard != null || SuppressedOfficialPrompts.Count == 0)
            return;

        foreach (CanvasItem item in SuppressedOfficialPrompts)
        {
            if (GodotObject.IsInstanceValid(item))
            {
                item.Visible = true;
            }
        }

        SuppressedOfficialPrompts.Clear();
    }

    [HarmonyPostfix]
    public static void AttachBannerDuringHandSelection(object[] __args, Task? __result)
    {
        CardModel? sourceCard = DelayedCastSystem.ActivePhantomCard;
        if (sourceCard == null || __result == null)
            return;

        Control? uiRoot = NCombatRoom.Instance?.Ui as Control;
        if (uiRoot == null || !GodotObject.IsInstanceValid(uiRoot))
            return;

        string promptText = DelayedCastOverlaySelectionBannerPatch.ExtractPromptText(__args);
        Control? banner = DelayedCastOverlaySelectionBannerPatch.BuildAndAttachBanner(
            uiRoot,
            sourceCard,
            promptText,
            placeAtBottom: false);

        if (banner != null)
        {
            SuppressedOfficialPrompts.RemoveWhere(item => !GodotObject.IsInstanceValid(item));

            List<CanvasItem> hiddenPrompts =
                DelayedCastOverlaySelectionBannerPatch.HideOfficialPromptNodes(uiRoot, promptText);
            foreach (CanvasItem item in hiddenPrompts)
            {
                SuppressedOfficialPrompts.Add(item);
            }

            CleanupBannerAfterTaskAsync(__result, banner);
        }
    }

    private static async void CleanupBannerAfterTaskAsync(Task selectionTask, Control banner)
    {
        try
        {
            await selectionTask;
        }
        catch
        {
            // 选牌取消或战斗结束时照常清理横幅
        }
        finally
        {
            // 只移除 TCS 横幅，绝不再把原版已关闭的常驻提示设回 Visible = true
            if (GodotObject.IsInstanceValid(banner))
            {
                banner.GetParent()?.RemoveChild(banner);
                banner.QueueFreeSafely();
            }
        }
    }
}