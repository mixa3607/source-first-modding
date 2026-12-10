using UnityEngine;

namespace Sfm.Mods.ConfigReloader;

internal sealed class NotificationOverlay
{
    private const float FadeDuration = 0.6f;
    private const int MaxStoredItems = 24;

    private readonly List<string> _lines = [];
    private string _header = string.Empty;
    private float _remainingSeconds;
    private float _totalDuration = 4.5f;
    private bool _isNeutralStatus;

    private Texture2D? _bgTexture;
    private Texture2D? _accentTexture;
    private Texture2D? _borderTexture;
    private GUIStyle? _solidRectStyle;
    private GUIStyle? _headerStyle;
    private GUIStyle? _lineStyle;
    private GUIStyle? _footerStyle;

    public void ShowChanges(IReadOnlyList<ConfigChangeRecord> changes, float durationSeconds)
    {
        if (changes.Count == 0)
            return;

        if (_isNeutralStatus)
            _lines.Clear();

        _isNeutralStatus = false;
        foreach (var change in changes)
        {
            if (_lines.Count >= MaxStoredItems)
                _lines.RemoveAt(0);
            _lines.Add(change.FormatDisplayLine());
        }

        _header = _lines.Count == 1
            ? "Config updated (1 change)"
            : $"Config updated ({_lines.Count} changes)";

        _totalDuration = Math.Max(0.8f, durationSeconds);
        _remainingSeconds = _totalDuration;
    }

    public void ShowStatus(string message, float durationSeconds)
    {
        _lines.Clear();
        _isNeutralStatus = true;
        _header = message;
        _totalDuration = Math.Max(0.8f, durationSeconds);
        _remainingSeconds = _totalDuration;
    }

    public void Tick(float unscaledDeltaTime)
    {
        if (_remainingSeconds <= 0f)
            return;

        var dt = Mathf.Clamp(unscaledDeltaTime, 0f, 0.1f);
        _remainingSeconds = Mathf.Max(0f, _remainingSeconds - dt);

        if (_remainingSeconds <= 0f)
        {
            _lines.Clear();
            _header = string.Empty;
            _isNeutralStatus = false;
        }
    }

    public void Draw(int maxVisibleItems)
    {
        if (_remainingSeconds <= 0f || string.IsNullOrEmpty(_header))
            return;

        EnsureResources();

        var alpha = _remainingSeconds < FadeDuration
            ? Mathf.Clamp01(_remainingSeconds / FadeDuration)
            : 1f;

        var screenWidth = Screen.width;
        if (screenWidth <= 40)
            return;

        const float outerMargin = 16f;
        const float padding = 12f;
        const float accentWidth = 4f;

        var panelWidth = Mathf.Min(520f, screenWidth - outerMargin * 2f);
        var textWidth = panelWidth - padding * 2f - accentWidth;

        var visibleCount = _lines.Count == 0
            ? 0
            : Math.Clamp(maxVisibleItems, 1, _lines.Count);

        var startIndex = Math.Max(0, _lines.Count - visibleCount);
        var hiddenCount = startIndex;

        var headerContent = new GUIContent(_header);
        var headerHeight = _headerStyle!.CalcHeight(headerContent, textWidth);

        var lineHeights = new float[visibleCount];
        var linesTotalHeight = 0f;
        for (var i = 0; i < visibleCount; i++)
        {
            var h = _lineStyle!.CalcHeight(new GUIContent(_lines[startIndex + i]), textWidth);
            lineHeights[i] = h;
            linesTotalHeight += h + 3f;
        }

        var footerText = hiddenCount > 0 ? $"+ {hiddenCount} earlier change(s)" : null;
        var footerHeight = footerText is not null
            ? _footerStyle!.CalcHeight(new GUIContent(footerText), textWidth) + 2f
            : 0f;

        var contentHeight = headerHeight + (visibleCount > 0 ? 6f + linesTotalHeight : 0f) + footerHeight;
        var panelHeight = padding * 2f + contentHeight;

        var x = screenWidth - panelWidth - outerMargin;
        var y = outerMargin;

        var prevColor = GUI.color;
        GUI.color = new Color(1f, 1f, 1f, alpha);

        var panelRect = new Rect(x, y, panelWidth, panelHeight);
        DrawSolidRect(panelRect, _bgTexture!);

        // Subtle 1px border
        DrawSolidRect(new Rect(x, y, panelWidth, 1f), _borderTexture!);
        DrawSolidRect(new Rect(x, y + panelHeight - 1f, panelWidth, 1f), _borderTexture!);
        DrawSolidRect(new Rect(x + panelWidth - 1f, y, 1f, panelHeight), _borderTexture!);

        // Left accent stripe
        DrawSolidRect(new Rect(x, y, accentWidth, panelHeight), _accentTexture!);

        var cursorX = x + accentWidth + padding;
        var cursorY = y + padding;

        GUI.Label(new Rect(cursorX, cursorY, textWidth, headerHeight), headerContent, _headerStyle);
        cursorY += headerHeight + 6f;

        for (var i = 0; i < visibleCount; i++)
        {
            var h = lineHeights[i];
            GUI.Label(new Rect(cursorX, cursorY, textWidth, h), _lines[startIndex + i], _lineStyle!);
            cursorY += h + 3f;
        }

        if (footerText is not null)
            GUI.Label(new Rect(cursorX, cursorY, textWidth, footerHeight), footerText, _footerStyle!);

        GUI.color = prevColor;
    }

    private void EnsureResources()
    {
        if (_bgTexture is null)
        {
            _bgTexture = CreateSolidTexture(new Color(0.08f, 0.09f, 0.12f, 0.90f));
            _accentTexture = CreateSolidTexture(new Color(0.28f, 0.78f, 0.45f, 1f));
            _borderTexture = CreateSolidTexture(new Color(1f, 1f, 1f, 0.16f));
        }

        if (_solidRectStyle is null)
            _solidRectStyle = new GUIStyle();

        var baseFont = GUI.skin.label.font ?? GUI.skin.font;

        if (_headerStyle is null)
        {
            _headerStyle = new GUIStyle
            {
                font = baseFont,
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                wordWrap = true,
                richText = false,
                alignment = TextAnchor.UpperLeft,
            };
            _headerStyle.normal.textColor = new Color(0.95f, 0.98f, 0.96f, 1f);
        }

        if (_lineStyle is null)
        {
            _lineStyle = new GUIStyle
            {
                font = baseFont,
                fontSize = 13,
                fontStyle = FontStyle.Normal,
                wordWrap = true,
                richText = false,
                alignment = TextAnchor.UpperLeft,
            };
            _lineStyle.normal.textColor = new Color(0.84f, 0.90f, 0.87f, 1f);
        }

        if (_footerStyle is null)
        {
            _footerStyle = new GUIStyle
            {
                font = baseFont,
                fontSize = 12,
                fontStyle = FontStyle.Italic,
                wordWrap = true,
                richText = false,
                alignment = TextAnchor.UpperLeft,
            };
            _footerStyle.normal.textColor = new Color(0.66f, 0.72f, 0.69f, 1f);
        }
    }

    private void DrawSolidRect(Rect rect, Texture2D texture)
    {
        if (Event.current.type != EventType.Repaint || rect.width <= 0f || rect.height <= 0f)
            return;

        _solidRectStyle!.normal.background = texture;
        _solidRectStyle.Draw(rect, GUIContent.none, false, false, false, false);
    }

    private static Texture2D CreateSolidTexture(Color color)
    {
        var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false)
        {
            hideFlags = HideFlags.HideAndDontSave,
        };
        tex.SetPixel(0, 0, color);
        tex.Apply();
        return tex;
    }
}
