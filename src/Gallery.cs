using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Paris.Engine.Graphics;

namespace TmntSavestates
{
    /// <summary>The saves as they're shown: which of them, and in what order.</summary>
    static class Gallery
    {
        [DllImport("shlwapi", CharSet = CharSet.Unicode)]
        static extern int StrCmpLogicalW(string a, string b); // (as Windows sorts files: Episode 2 before Episode 10)

        static readonly Comparer<string> Natural = Comparer<string>.Create(StrCmpLogicalW);

        public static readonly string[] Orders = { "Oldest first", "Newest first", "By name", "By place" };

        public static int Order;
        public static string Search = "";
        public static string Place; // (null: all of them)

        public static List<Mod.Save> Shown { get; private set; } = new List<Mod.Save>();

        public static IEnumerable<string> Places => Mod.Saves.Select(s => s.Place).Distinct().OrderBy(p => p, Natural);

        public static void Arrange()
        {
            if (!Mod.Saves.Exists(s => s.Place == Place))
                Place = null;
            string search = Search.Trim();
            var some = Mod.Saves.Where(s => (Place == null || s.Place == Place) && s.Name.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0);
            if (Order == 1)
                some = some.Reverse();
            else if (Order == 2)
                some = some.OrderBy(s => s.Name, Natural);
            else if (Order == 3)
                some = some.OrderBy(s => s.Place, Natural).ThenBy(s => s.Time);
            Shown = some.ToList();
        }

        /// <summary>Everything again, if it's hidden otherwise (a new one).</summary>
        public static void Reveal(Mod.Save save)
        {
            Arrange();
            if (Shown.Contains(save))
                return;
            Search = "";
            Place = null;
            Arrange();
        }

        // ---- The sheet ----

        const int Columns = 16, Rows = 9, Pages = 64, Depth = 2;

        static readonly BlendState Layered = new BlendState
        {
            ColorSourceBlend = Blend.Zero, ColorDestinationBlend = Blend.SourceColor,
            AlphaSourceBlend = Blend.Zero, AlphaDestinationBlend = Blend.One,
        };

        static readonly Stopwatch _since = Stopwatch.StartNew();
        static readonly Color[] _tiles = new Color[Columns * Rows];
        static Texture2D _sheet;
        static SpriteBatch _batch;
        static bool _off;

        static uint Rank(uint n)
        {
            n = n * 0x9E3779B1 + 0x5B1D3A77;
            n = (n ^ n >> 16) * 0x85EBCA6B;
            n = (n ^ n >> 13) * 0xC2B2AE35;
            return (n ^ n >> 16) >> 31;
        }

        static bool Turn(double page)
        {
            uint first = (uint)page;
            double part = Math.Max(page - first - 0.5, 0) * 2;
            part *= part * (3 - 2 * part);
            bool changed = false;
            for (uint i = 0; i < _tiles.Length; i++)
            {
                double tile = Rank(first % Pages * Columns * Rows + i) * (1 - part) + Rank((first + 1) % Pages * Columns * Rows + i) * part;
                int shade = 255 - (int)Math.Round(tile * Depth);
                changed |= _tiles[i].R != shade;
                _tiles[i] = new Color(shade, shade, shade);
            }
            return changed;
        }

        public static void Refresh(GraphicsDevice device)
        {
            if (_off)
                return;
            try
            {
                var view = Renderer.Singleton?.CreateDefaultViewPort() ?? default;
                if (view.Width <= 0 || view.Height <= 0)
                    return;
                if (_sheet == null)
                {
                    _batch = new SpriteBatch(device);
                    _sheet = new Texture2D(device, Columns, Rows, false, SurfaceFormat.Color);
                }
                if (Turn(_since.Elapsed.TotalSeconds / 2))
                    _sheet.SetData(_tiles);
                ImGuiScreen.Over(device, () =>
                {
                    device.Viewport = view;
                    _batch.Begin(SpriteSortMode.Deferred, Layered, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone);
                    _batch.Draw(_sheet, new Rectangle(0, 0, view.Width, view.Height), Color.White);
                    _batch.End();
                });
            }
            catch (Exception e)
            {
                _off = true;
                Log.Write(e.ToString());
            }
        }
    }
}
