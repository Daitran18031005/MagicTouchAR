using System;
using System.Reflection;
using MagicTouch.Gameplay;
using MagicTouch.Recognition;
using MagicTouch.UI;
using UnityEngine;

namespace MagicTouch.EditorTools
{
    public static class EnemySymbolTestChecks
    {
        private static void Require(bool ok, string message) { if (!ok) throw new Exception(message); }

        public static string Run()
        {
            var root = new GameObject("Temporary symbol test checks") { hideFlags = HideFlags.HideAndDontSave };
            root.SetActive(false);
            var mode = root.AddComponent<EnemySymbolTestSettings>();
            var spawner = root.AddComponent<EnemySpawner>();
            var instance = typeof(EnemySymbolTestSettings).GetField("<Instance>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic);
            var previous = EnemySymbolTestSettings.Instance;
            instance.SetValue(null, mode);
            var pool = typeof(EnemySpawner).GetField("_availableSymbols", BindingFlags.Instance | BindingFlags.NonPublic);
            var pick = typeof(EnemySpawner).GetMethod("PickRandomSymbol", BindingFlags.Instance | BindingFlags.NonPublic);
            var original = (GestureSymbol[])pool.GetValue(spawner);
            var oldRandom = UnityEngine.Random.state;
            try
            {
                Require(!EnemySymbolTestSettings.IsActive, "Test mode should default to OFF");
                mode.Configure(true, GestureSymbol.X);
                for (int i = 0; i < 100; i++) Require((GestureSymbol)pick.Invoke(spawner, null) == GestureSymbol.X, "X-only filter failed");
                mode.Configure(true, GestureSymbol.E);
                for (int i = 0; i < 100; i++) Require((GestureSymbol)pick.Invoke(spawner, null) == GestureSymbol.E, "E-only filter failed");
                mode.Configure(true, GestureSymbol.X, GestureSymbol.E);
                bool seenX = false, seenE = false;
                for (int i = 0; i < 200; i++)
                {
                    var symbol = (GestureSymbol)pick.Invoke(spawner, null);
                    Require(symbol == GestureSymbol.X || symbol == GestureSymbol.E, "Unselected symbol escaped filter");
                    seenX |= symbol == GestureSymbol.X; seenE |= symbol == GestureSymbol.E;
                }
                Require(seenX && seenE, "Combined pool never produced both symbols");
                Require(mode.SetSymbolEnabled(GestureSymbol.E, false), "Could not deselect E");
                Require(!mode.SetSymbolEnabled(GestureSymbol.X, false), "Last selected symbol was removed");
                foreach (var invalid in new[] { Array.Empty<GestureSymbol>(), new[] { GestureSymbol.Unknown } })
                {
                    bool rejected = false;
                    try { mode.Configure(true, invalid); } catch (ArgumentException) { rejected = true; }
                    Require(rejected, "Invalid selection was accepted");
                }
                mode.Configure(false, GestureSymbol.X);
                Require(!EnemySymbolTestSettings.TryPickSymbol(out _), "Turning OFF did not restore normal picking");
                Require(ReferenceEquals(pool.GetValue(spawner), original), "Normal symbol pool was modified");
                return "PASS: 400 spawn picks (X, E, X/E), Settings selection, empty/invalid selection guards, mode OFF and original pool unchanged.";
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
                instance.SetValue(null, previous);
                UnityEngine.Random.state = oldRandom;
            }
        }
    }
}
