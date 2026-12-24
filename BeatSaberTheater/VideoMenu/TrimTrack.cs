using System;
using System.Collections.Generic;
using System.Linq;
using BeatSaberMarkupLanguage;
using HMUI;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace BeatSaberTheater.VideoMenu;

// One timeline track of the trim view, drawn like the ScoreSaber and BeatLeader replay scrubbers: a fixed 86 x 6
// layout element (not stretched, not ignoreLayout) holding a thin dark base bar, coloured ranges, white ticks and a
// knob. Every image uses BSML's no-glow material, so nothing blooms, and is an ImageView, which follows the menu
// screen's curve like the text around it.
internal sealed class TrimTrack : MonoBehaviour, IPointerDownHandler, IDragHandler, IPointerUpHandler
{
    internal const float Width = 86f;
    internal const float Height = 6f;
    private const float BarHeight = 1.2f;

    private static Sprite? _roundRect;
    private static bool _spriteSearched;
    private static readonly Dictionary<float, Sprite> Rounded = new();

    private readonly List<GameObject> _marks = new();
    private RectTransform _rect = null!;
    private bool _reportsDrag;
    private RectTransform? _knob;
    private TextMeshProUGUI? _knobLabel;
    private float _knobPosition = -1f;

    // Song track: Down, Drag and Up, with Pressed true in between. Video track: Down only.
    internal event Action<float>? Down;
    internal event Action<float>? Drag;
    internal event Action<float>? Up;
    internal bool Pressed { get; private set; }
    internal RectTransform Rect => _rect;

    internal static TrimTrack Create(Transform parent, string name, bool reportsDrag)
    {
        var gameObject = new GameObject(name, typeof(RectTransform), typeof(LayoutElement), typeof(CanvasRenderer),
            typeof(Image));
        var rect = (RectTransform)gameObject.transform;
        rect.SetParent(parent, false);
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = new Vector2(Width, Height);
        var layout = gameObject.GetComponent<LayoutElement>();
        layout.minWidth = layout.preferredWidth = Width;
        layout.minHeight = layout.preferredHeight = Height;
        layout.flexibleWidth = layout.flexibleHeight = 0f;

        // The hit area. Alpha 1/255 rather than 0: a fully transparent image may be skipped by the raycaster.
        var hit = gameObject.GetComponent<Image>();
        hit.material = NoGlow;
        hit.color = new Color(1f, 1f, 1f, 1f / 255f);
        hit.raycastTarget = true;
        hit.canvasRenderer.cullTransparentMesh = false;

        var track = gameObject.AddComponent<TrimTrack>();
        track._rect = rect;
        track._reportsDrag = reportsDrag;
        return track;
    }

    private static Material NoGlow => BeatSaberMarkupLanguage.Utilities.ImageResources.NoGlowMat;

    private static Sprite? RoundRect
    {
        get
        {
            // Search again only when a found sprite was unloaded since.
            if (_spriteSearched && (_roundRect is null || _roundRect != null)) return _roundRect;
            _spriteSearched = true;
            _roundRect = Resources.FindObjectsOfTypeAll<Sprite>().FirstOrDefault(sprite => sprite.name == "RoundRect10");
            return _roundRect;
        }
    }

    internal void CancelPress() => Pressed = false;

    public void OnPointerDown(PointerEventData eventData)
    {
        if (!Fraction(eventData, out var fraction)) return;
        if (_reportsDrag) Pressed = true;
        Down?.Invoke(fraction);
    }

    public void OnDrag(PointerEventData eventData)
    {
        if (!_reportsDrag || !Pressed || !Fraction(eventData, out var fraction)) return;
        Drag?.Invoke(fraction);
    }

    public void OnPointerUp(PointerEventData eventData)
    {
        if (!_reportsDrag || !Pressed) return;
        Pressed = false;
        if (Fraction(eventData, out var fraction)) Up?.Invoke(fraction);
    }

    private void OnDisable() => Pressed = false;

    private bool Fraction(PointerEventData eventData, out float fraction)
    {
        fraction = 0f;
        if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(_rect, eventData.position,
                eventData.pressEventCamera, out var local)) return false;
        var bounds = _rect.rect;
        if (bounds.width <= 0) return false;
        fraction = Mathf.Clamp01((local.x - bounds.xMin) / bounds.width);
        return true;
    }

    // Removes the bars and ticks. The knob and its label stay.
    internal void Clear()
    {
        foreach (var mark in _marks) Destroy(mark);
        _marks.Clear();
    }

    // A range of the thin bar, vertically centred.
    internal void Bar(double from, double to, Color color)
    {
        var x0 = Mathf.Clamp01((float)from);
        var x1 = Mathf.Clamp01((float)to);
        if (x1 <= x0) return;
        var image = Mark("Trim bar", color, BarHeight);
        var rect = image.rectTransform;
        rect.anchorMin = new Vector2(x0, 0.5f);
        rect.anchorMax = new Vector2(x1, 0.5f);
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = new Vector2(0f, BarHeight);
        rect.anchoredPosition = Vector2.zero;
        _marks.Add(image.gameObject);
    }

    internal void Tick(double at, float width, float height, Color color)
    {
        var image = Mark("Trim tick", color, width);
        Place(image.rectTransform, (float)at, width, height);
        _marks.Add(image.gameObject);
    }

    // Creates the knob once, with an optional time label above it. It starts hidden.
    internal void SetupKnob(float size, Color color, float labelSize)
    {
        if (_knob != null) return;
        var image = Mark("Trim knob", color, size);
        _knob = image.rectTransform;
        Place(_knob, 0f, size, size);
        if (labelSize > 0)
        {
            var label = BeatSaberUI.CreateText(_knob, " ", new Vector2(0f, size / 2 + 1.4f), new Vector2(14f, 3f));
            label.fontSize = labelSize;
            label.alignment = TextAlignmentOptions.Center;
            label.color = color;
            label.enableWordWrapping = false;
            label.raycastTarget = false;
            var rect = label.rectTransform;
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
            rect.anchoredPosition = new Vector2(0f, size / 2 + 1.4f);
            rect.sizeDelta = new Vector2(14f, 3f);
            _knobLabel = label;
        }
        _knob.gameObject.SetActive(false);
    }

    // Moves the knob, at most as often as the trim view's 10 Hz poll calls it.
    internal void MoveKnob(double position, string? label)
    {
        if (_knob == null) return;
        if (!_knob.gameObject.activeSelf) _knob.gameObject.SetActive(true);
        // Redraws add bars after it; keep it on top.
        if (_knob.GetSiblingIndex() != _rect.childCount - 1) _knob.SetAsLastSibling();
        var x = Mathf.Clamp01((float)position);
        if (!Mathf.Approximately(x, _knobPosition))
        {
            _knobPosition = x;
            _knob.anchorMin = _knob.anchorMax = new Vector2(x, 0.5f);
        }
        if (_knobLabel != null && label != null && _knobLabel.text != label) _knobLabel.text = label;
    }

    internal void HideKnob()
    {
        if (_knob != null && _knob.gameObject.activeSelf) _knob.gameObject.SetActive(false);
    }

    private static void Place(RectTransform rect, float at, float width, float height)
    {
        rect.anchorMin = rect.anchorMax = new Vector2(Mathf.Clamp01(at), 0.5f);
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = new Vector2(width, height);
        rect.anchoredPosition = Vector2.zero;
    }

    private Image Mark(string name, Color color, float smallest)
    {
        var gameObject = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(ImageView));
        var image = gameObject.GetComponent<ImageView>();
        image.material = NoGlow;
        image.color = color;
        image.raycastTarget = false;
        image.rectTransform.SetParent(_rect, false);
        if (RoundRect is { } sprite)
        {
            image.sprite = sprite;
            image.type = Image.Type.Sliced;
            image.sprite = RoundedFor(sprite, smallest, image.pixelsPerUnit);
        }
        return image;
    }

    // A copy of the sprite whose corners are half the mark's smallest side: a pill, or a circle. ImageView ignores
    // pixelsPerUnitMultiplier, so the sprite's own pixels per unit carry the scale. One cached copy per mark size.
    private static Sprite RoundedFor(Sprite sprite, float smallest, float pixelsPerUnit)
    {
        if (Rounded.TryGetValue(smallest, out var cached) && cached != null && cached.texture == sprite.texture) return cached;
        var border = Mathf.Max(sprite.border.y, sprite.border.w);
        if (border <= 0 || pixelsPerUnit <= 0) return sprite;
        try
        {
            var scale = border / (smallest / 2 * pixelsPerUnit);
            var copy = Sprite.Create(sprite.texture, sprite.textureRect, new Vector2(0.5f, 0.5f),
                sprite.pixelsPerUnit * scale, 0, SpriteMeshType.FullRect, sprite.border);
            copy.name = "Theater trim round rect";
            copy.hideFlags = HideFlags.DontUnloadUnusedAsset;
            Rounded[smallest] = copy;
            return copy;
        }
        catch (Exception)
        {
            // A tightly packed sprite has no texture rect. Its own corners are only a little too long.
            return sprite;
        }
    }
}
