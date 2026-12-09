using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using ImGuiNET;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace TmntSavestates
{
    /// <summary>Dear ImGui on the game's window: its input from FNA, its triangles drawn with FNA, over the game's picture.</summary>
    sealed unsafe class ImGuiScreen
    {
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibrary(string path);

        [DllImport("user32")]
        static extern uint GetDoubleClickTime();

        static readonly VertexDeclaration Vertices = new VertexDeclaration(sizeof(ImDrawVert),
            new VertexElement(0, VertexElementFormat.Vector2, VertexElementUsage.Position, 0),
            new VertexElement(8, VertexElementFormat.Vector2, VertexElementUsage.TextureCoordinate, 0),
            new VertexElement(16, VertexElementFormat.Color, VertexElementUsage.Color, 0));

        static readonly RasterizerState Clipped = new RasterizerState { CullMode = CullMode.None, ScissorTestEnable = true };

        readonly GraphicsDevice _device;
        readonly BasicEffect _effect;
        readonly Stopwatch _clock = Stopwatch.StartNew();
        double _last;
        DynamicVertexBuffer _vertices;
        DynamicIndexBuffer _indices;
        Texture2D _font;
        float _fontSize;
        int _wheel;

        // (what ImGui names a texture by is its place in this list, plus one)
        readonly List<Texture2D> _textures = new List<Texture2D>();

        /// <summary>ImGui's own library is inside this program, but Windows only loads libraries from files: it's put next to it.</summary>
        public ImGuiScreen(GraphicsDevice device, string folder)
        {
            string dll = Path.Combine(folder, "cimgui.dll");
            var bytes = Start.Resource("cimgui.dll");
            if (!File.Exists(dll) || !File.ReadAllBytes(dll).SequenceEqual(bytes))
                File.WriteAllBytes(dll, bytes);
            if (LoadLibrary(dll) == IntPtr.Zero)
                throw new DllNotFoundException($"{dll} (error {Marshal.GetLastWin32Error()})");
            _device = device;
            _effect = new BasicEffect(device) { TextureEnabled = true, VertexColorEnabled = true };
            ImGui.CreateContext();
            var io = ImGui.GetIO();
            io.NativePtr->IniFilename = null; // (nothing of its own on the disk)
            io.ConfigFlags |= ImGuiConfigFlags.NavEnableKeyboard | ImGuiConfigFlags.NavEnableGamepad;
            io.BackendFlags |= ImGuiBackendFlags.HasGamepad | ImGuiBackendFlags.RendererHasVtxOffset;
            io.MouseDoubleClickTime = GetDoubleClickTime() / 1000f; // (as it's set in Windows)
            io.MouseDrawCursor = true; // (the game hides the mouse's, or draws its own)
            _wheel = Mouse.GetState().ScrollWheelValue;
            TextInputEXT.TextInput += c =>
            {
                if (_typing && !char.IsControl(c)) // (Enter, Backspace and the like come as keys)
                    ImGui.GetIO().AddInputCharacterUTF16(c);
            };
        }

        // Text is asked of Windows only while there's a field for it (and left on if the game had it on)
        bool _typing, _asked;

        void Typing(bool wanted)
        {
            if (wanted == _typing)
                return;
            _typing = wanted;
            if (wanted && SDL2.SDL.SDL_IsTextInputActive() == SDL2.SDL.SDL_bool.SDL_FALSE)
            {
                TextInputEXT.StartTextInput();
                _asked = true;
            }
            else if (!wanted && _asked)
            {
                TextInputEXT.StopTextInput();
                _asked = false;
            }
        }

        /// <summary>The window's been closed.</summary>
        public void Leave() => Typing(false);

        // ---- A frame ----

        /// <summary>The text's height, in the window's pixels.</summary>
        public float FontSize => _fontSize;

        public void Begin(bool active)
        {
            var io = ImGui.GetIO();
            int w = _device.PresentationParameters.BackBufferWidth, h = _device.PresentationParameters.BackBufferHeight;
            io.DisplaySize = new System.Numerics.Vector2(w, h);
            double now = _clock.Elapsed.TotalSeconds;
            io.DeltaTime = (float)Math.Min(Math.Max(now - _last, 1e-4), 0.1);
            _last = now;
            LoadFont((float)Math.Round(Math.Max(13, h * 0.0215)));
            _textures.Clear();
            io.Fonts.SetTexID(Name(_font));
            Input(io, active);
            ImGui.NewFrame();
            Typing(io.WantTextInput);
        }

        /// <summary>A texture's name, for ImGui.Image, this frame.</summary>
        public IntPtr Name(Texture2D texture)
        {
            _textures.Add(texture);
            return (IntPtr)_textures.Count;
        }

        void LoadFont(float size)
        {
            if (size == _fontSize)
                return;
            _fontSize = size;
            var fonts = ImGui.GetIO().Fonts;
            fonts.Clear();
            string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "segoeui.ttf");
            if (File.Exists(file))
                fonts.AddFontFromFileTTF(file, size);
            else
                fonts.AddFontDefault();
            fonts.GetTexDataAsRGBA32(out IntPtr pixels, out int w, out int h, out int bytes);
            _font?.Dispose();
            _font = new Texture2D(_device, w, h, false, SurfaceFormat.Color);
            _font.SetDataPointerEXT(0, null, pixels, w * h * bytes);
            fonts.ClearTexData();
        }

        // ---- Input ----

        static readonly (Keys, ImGuiKey)[] KeyNames =
        {
            (Keys.Tab, ImGuiKey.Tab), (Keys.Left, ImGuiKey.LeftArrow), (Keys.Right, ImGuiKey.RightArrow), (Keys.Up, ImGuiKey.UpArrow),
            (Keys.Down, ImGuiKey.DownArrow), (Keys.Enter, ImGuiKey.Enter), (Keys.Space, ImGuiKey.Space), (Keys.Home, ImGuiKey.Home),
            (Keys.End, ImGuiKey.End), (Keys.PageUp, ImGuiKey.PageUp), (Keys.PageDown, ImGuiKey.PageDown),
            // (for typing)
            (Keys.Back, ImGuiKey.Backspace), (Keys.Delete, ImGuiKey.Delete), (Keys.LeftControl, ImGuiKey.ModCtrl), (Keys.RightControl, ImGuiKey.ModCtrl),
            (Keys.LeftShift, ImGuiKey.ModShift), (Keys.RightShift, ImGuiKey.ModShift), (Keys.A, ImGuiKey.A), (Keys.C, ImGuiKey.C),
            (Keys.V, ImGuiKey.V), (Keys.X, ImGuiKey.X), (Keys.Y, ImGuiKey.Y), (Keys.Z, ImGuiKey.Z),
        };

        static readonly (Buttons, ImGuiKey)[] ButtonNames =
        {
            (Buttons.A, ImGuiKey.GamepadFaceDown), (Buttons.X, ImGuiKey.GamepadFaceLeft),
            (Buttons.DPadUp, ImGuiKey.GamepadDpadUp), (Buttons.DPadDown, ImGuiKey.GamepadDpadDown),
            (Buttons.DPadLeft, ImGuiKey.GamepadDpadLeft), (Buttons.DPadRight, ImGuiKey.GamepadDpadRight),
            (Buttons.LeftShoulder, ImGuiKey.GamepadL1), (Buttons.RightShoulder, ImGuiKey.GamepadR1),
            // (the stick moves as the D-pad does: on its own ImGui would scroll with it)
            (Buttons.LeftThumbstickUp, ImGuiKey.GamepadDpadUp), (Buttons.LeftThumbstickDown, ImGuiKey.GamepadDpadDown),
            (Buttons.LeftThumbstickLeft, ImGuiKey.GamepadDpadLeft), (Buttons.LeftThumbstickRight, ImGuiKey.GamepadDpadRight),
        };

        readonly HashSet<ImGuiKey> _down = new HashSet<ImGuiKey>();

        void Input(ImGuiIOPtr io, bool active)
        {
            var mouse = Mouse.GetState();
            io.AddMousePosEvent(mouse.X, mouse.Y);
            io.AddMouseButtonEvent(0, active && mouse.LeftButton == ButtonState.Pressed);
            io.AddMouseButtonEvent(1, active && mouse.RightButton == ButtonState.Pressed);
            if (active && mouse.ScrollWheelValue != _wheel)
                io.AddMouseWheelEvent(0, (mouse.ScrollWheelValue - _wheel) / 120f);
            _wheel = mouse.ScrollWheelValue;
            _down.Clear();
            if (active)
            {
                var keys = Keyboard.GetState();
                foreach (var (key, name) in KeyNames)
                    if (keys.IsKeyDown(key))
                        _down.Add(name);
                for (int i = 0; i < 4; i++)
                {
                    var pad = GamePad.GetState((PlayerIndex)i);
                    if (pad.IsConnected)
                        foreach (var (button, name) in ButtonNames)
                            if (pad.IsButtonDown(button))
                                _down.Add(name);
                }
            }
            foreach (var (_, name) in KeyNames)
                io.AddKeyEvent(name, _down.Contains(name));
            foreach (var (_, name) in ButtonNames)
                io.AddKeyEvent(name, _down.Contains(name));
        }

        // ---- Drawing ----

        public void End()
        {
            ImGui.Render();
            var data = ImGui.GetDrawData();
            if (data.TotalVtxCount == 0)
                return;
            Over(_device, () =>
            {
                Fill(data);
                int w = _device.PresentationParameters.BackBufferWidth, h = _device.PresentationParameters.BackBufferHeight;
                _device.Viewport = new Viewport(0, 0, w, h);
                _device.BlendState = BlendState.NonPremultiplied;
                _device.DepthStencilState = DepthStencilState.None;
                _device.RasterizerState = Clipped;
                _device.SamplerStates[0] = SamplerState.LinearClamp;
                _effect.Projection = Matrix.CreateOrthographicOffCenter(0, w, h, 0, -1, 1);
                Draw(data, w, h);
            });
        }

        // (the game sets most of this up each time it draws, but not all: put back after)
        public static void Over(GraphicsDevice device, Action draw)
        {
            var blend = device.BlendState;
            var depth = device.DepthStencilState;
            var raster = device.RasterizerState;
            var sampler = device.SamplerStates[0];
            var texture = device.Textures[0];
            var viewport = device.Viewport;
            var scissor = device.ScissorRectangle;
            var indices = device.Indices;
            try { draw(); }
            finally
            {
                device.SetVertexBuffer(null);
                device.Indices = indices;
                device.ScissorRectangle = scissor;
                device.Viewport = viewport;
                device.Textures[0] = texture;
                device.SamplerStates[0] = sampler;
                device.RasterizerState = raster;
                device.DepthStencilState = depth;
                device.BlendState = blend;
            }
        }

        void Fill(ImDrawDataPtr data)
        {
            if (_vertices == null || _vertices.VertexCount < data.TotalVtxCount)
            {
                _vertices?.Dispose();
                _vertices = new DynamicVertexBuffer(_device, Vertices, data.TotalVtxCount * 3 / 2, BufferUsage.WriteOnly);
            }
            if (_indices == null || _indices.IndexCount < data.TotalIdxCount)
            {
                _indices?.Dispose();
                _indices = new DynamicIndexBuffer(_device, IndexElementSize.SixteenBits, data.TotalIdxCount * 3 / 2, BufferUsage.WriteOnly);
            }
            int v = 0, i = 0;
            var how = SetDataOptions.Discard;
            for (int n = 0; n < data.CmdListsCount; n++)
            {
                var list = data.CmdLists[n];
                _vertices.SetDataPointerEXT(v * sizeof(ImDrawVert), list.VtxBuffer.Data, list.VtxBuffer.Size * sizeof(ImDrawVert), how);
                _indices.SetDataPointerEXT(i * 2, list.IdxBuffer.Data, list.IdxBuffer.Size * 2, how);
                how = SetDataOptions.NoOverwrite;
                v += list.VtxBuffer.Size;
                i += list.IdxBuffer.Size;
            }
        }

        void Draw(ImDrawDataPtr data, int w, int h)
        {
            _device.SetVertexBuffer(_vertices);
            _device.Indices = _indices;
            var window = new Rectangle(0, 0, w, h);
            int v = 0, i = 0;
            for (int n = 0; n < data.CmdListsCount; n++)
            {
                var list = data.CmdLists[n];
                for (int c = 0; c < list.CmdBuffer.Size; c++)
                {
                    var cmd = list.CmdBuffer[c];
                    if (cmd.ElemCount == 0 || cmd.UserCallback != IntPtr.Zero)
                        continue;
                    var clip = Rectangle.Intersect(window, new Rectangle((int)cmd.ClipRect.X, (int)cmd.ClipRect.Y,
                        (int)(cmd.ClipRect.Z - cmd.ClipRect.X), (int)(cmd.ClipRect.W - cmd.ClipRect.Y)));
                    if (clip.Width <= 0 || clip.Height <= 0)
                        continue;
                    _device.ScissorRectangle = clip;
                    _effect.Texture = _textures[(int)cmd.GetTexID() - 1];
                    _effect.CurrentTechnique.Passes[0].Apply();
                    _device.DrawIndexedPrimitives(PrimitiveType.TriangleList, v + (int)cmd.VtxOffset, 0, list.VtxBuffer.Size,
                        i + (int)cmd.IdxOffset, (int)cmd.ElemCount / 3);
                }
                v += list.VtxBuffer.Size;
                i += list.IdxBuffer.Size;
            }
        }
    }
}
