using System;
using System.Linq;
using MagicTouch.Online;
using MagicTouch.Recognition;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace MagicTouch.UI
{
    /// <summary>Temporary practice controls inside Settings; state lasts only for this Play session.</summary>
    [DisallowMultipleComponent]
    public sealed class EnemySymbolTestSettings : MonoBehaviour
    {
        public static EnemySymbolTestSettings Instance { get; private set; }
        public static bool IsActive => Instance != null && Instance._enabled;
        private static readonly GestureSymbol[] Choices = {
            GestureSymbol.V, GestureSymbol.Caret, GestureSymbol.HorizontalLine, GestureSymbol.VerticalLine,
            GestureSymbol.O, GestureSymbol.Z, GestureSymbol.W, GestureSymbol.E, GestureSymbol.X, GestureSymbol.S
        };
        private static readonly string[] Labels = { "V", "^", "-", "|", "O", "Z", "W", "E", "X", "S" };
        private bool _enabled;
        private GestureSymbol[] _symbols = { GestureSymbol.X, GestureSymbol.E };
        private Button _modeButton;
        private readonly Button[] _symbolButtons = new Button[10];
        private TMP_Text _hint;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetSession() => Instance = null;

        private void Awake() => Instance = this;
        private void OnDestroy() { if (Instance == this) Instance = null; }
        private void Start() => Build(GetComponent<MenuManager>());

        private void Build(MenuManager menu)
        {
            if (menu == null) return;
            var kit = OnlineUiKit.TryCreate(menu, out string missing);
            if (kit == null) { Debug.LogWarning("[SymbolTest] Cannot build Settings controls: " + missing); return; }
            var design = (RectTransform)menu.settingsPanel.transform.Find("SafeArea/Design");
            if (design.Find("SymbolTestModeButton") != null) return;
            var fit = design.GetComponent<ReferencePanelFit>();
            if (fit != null) { fit.designSize = new Vector2(820, 1450); fit.Refit(); }
            ((RectTransform)design.Find("Tablet")).sizeDelta = new Vector2(770, 1330);
            Move(design, "HeaderRibbon", 625);
            Move(design, "MusicLabel", 450); Move(design, "MusicVolume", 370);
            Move(design, "EffectsLabel", 270); Move(design, "EffectsVolume", 190);
            Move(design, "DifficultyLabel", 75);
            Move(design, "EasyButton", -15); Move(design, "NormalButton", -15); Move(design, "HardButton", -15);
            Move(design, "DifficultyHint", -95); Move(design, "BackButton", -575);
            _modeButton = kit.BannerButton(design, "SymbolTestModeButton", "TEST MODE: OFF",
                new Vector2(0, -185), new Vector2(650, 80), () =>
                {
                    menu.PlayButtonClick();
                    Configure(!_enabled, _symbols);
                }, 26);
            for (int i = 0; i < Choices.Length; i++)
            {
                int index = i;
                _symbolButtons[i] = kit.BannerButton(design, "SymbolTest_" + Choices[i], Labels[i],
                    new Vector2((i % 5 - 2) * 132, -285 - i / 5 * 90), new Vector2(118, 76), () =>
                    {
                        menu.PlayButtonClick();
                        if (!SetSymbolEnabled(Choices[index], !_symbols.Contains(Choices[index])))
                            _hint.text = "KEEP AT LEAST ONE SYMBOL";
                    }, 30);
            }
            _hint = kit.Label(design, "SymbolTestHint", "", new Vector2(0, -465), new Vector2(680, 70), 16, OnlineUiKit.Muted);
            Refresh();
        }

        private static void Move(Transform design, string name, float y)
        {
            var rect = design.Find(name) as RectTransform;
            if (rect != null) rect.anchoredPosition = new Vector2(rect.anchoredPosition.x, y);
        }

        public void Configure(bool enabled, params GestureSymbol[] symbols)
        {
            if (symbols == null || symbols.Length == 0 || symbols.Any(s => Array.IndexOf(Choices, s) < 0))
                throw new ArgumentException("Select at least one supported symbol.", nameof(symbols));
            _symbols = symbols.Distinct().ToArray();
            _enabled = enabled;
            Refresh();
        }

        public bool SetSymbolEnabled(GestureSymbol symbol, bool selected)
        {
            if (Array.IndexOf(Choices, symbol) < 0) throw new ArgumentException("Unsupported test symbol.", nameof(symbol));
            if (!selected && _symbols.Length == 1 && _symbols[0] == symbol) return false;
            Configure(_enabled, selected ? _symbols.Concat(new[] { symbol }).ToArray() : _symbols.Where(s => s != symbol).ToArray());
            return true;
        }

        public static bool TryPickSymbol(out GestureSymbol symbol)
        {
            symbol = GestureSymbol.None;
            if (!IsActive) return false;
            symbol = Instance._symbols[UnityEngine.Random.Range(0, Instance._symbols.Length)];
            return true;
        }

        private void Refresh()
        {
            if (_modeButton != null)
            {
                _modeButton.GetComponentInChildren<TMP_Text>(true).text = "TEST MODE: " + (_enabled ? "ON" : "OFF");
                _modeButton.image.color = _enabled ? new Color32(148, 255, 130, 255) : Color.white;
            }
            for (int i = 0; i < _symbolButtons.Length; i++)
                if (_symbolButtons[i] != null)
                    _symbolButtons[i].image.color = _symbols.Contains(Choices[i]) ? new Color32(148, 255, 130, 255) : Color.white;
            if (_hint != null) _hint.text = _enabled
                ? "SELECTED SYMBOLS ONLY\nNEW ENEMIES - RESTART TO CLEAR OLD ONES"
                : "SELECT SYMBOLS ABOVE, THEN TURN TEST ON\nTEST RESETS WHEN YOU EXIT PLAY";
        }
    }
}
