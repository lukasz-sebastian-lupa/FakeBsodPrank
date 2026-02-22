using System.Diagnostics;
using System.Media;
using System.Runtime.InteropServices;
using Timer = System.Windows.Forms.Timer;
// ReSharper disable InconsistentNaming

namespace FakeBsodPrank
{
   /// <summary>
   /// Provides the entry point and main logic for the prank application, including initialization, input monitoring,
   /// and display of prank overlays.
   /// </summary>
   /// <remarks>This class is intended for internal use as the application's startup and orchestration logic.
   /// It sets up global input hooks to detect keyboard and mouse activity, manages the prank controller, and handles
   /// application configuration. The prank overlays are triggered by user input and can be exited using a specific key
   /// combination (Ctrl + Alt + Shift + Q) or automatically after a configurable timeout. The class is not intended to
   /// be used directly by external code.</remarks>
   internal static class Program
   {
      // --- CONFIG ---
      // "Panic exit" (hard to press accidentally):
      // Ctrl + Alt + Shift + Q
      private const Keys ExitKey = Keys.Q;
      private const int AutoExitSeconds = 60; // safety: auto-exit after N seconds (set 0 to disable)

      private const int WM_LBUTTONDOWN = 0x0201;
      private const int WM_RBUTTONDOWN = 0x0204;
      private const int WM_MBUTTONDOWN = 0x0207;
      private const int WM_XBUTTONDOWN = 0x020B;

      [STAThread]
      private static void Main()
      {
         ApplicationConfiguration.Initialize();

         using var hook = new GlobalInputHook();
         var controller = new PrankController(hook);

         Application.Run(controller.HiddenContextForm);
      }

      /// <summary>
      /// Controls the activation and display of prank overlay forms in response to global input events.
      /// </summary>
      /// <remarks>PrankController manages the lifecycle of prank overlays, including full-screen forms and
      /// input hooks. It listens for global input and triggers prank screens when armed. The controller ensures
      /// overlays are shown on all monitors and provides a hidden context form to maintain a message loop. The prank
      /// can be exited using a specific key combination (Ctrl+Alt+Shift+Q).</remarks>
      private sealed class PrankController
      {
         private readonly GlobalInputHook _hook;
         private readonly List<Form> _forms = [];
         private bool _armed = true;
         private bool _triggered = false;

         public Form HiddenContextForm { get; }

         private readonly Timer _autoExitTimer = new() { Interval = 250 };
         private DateTime _triggeredAt;

         public PrankController(GlobalInputHook hook)
         {
            _hook = hook;

            // Hidden "message pump" form
            HiddenContextForm = new Form
            {
               ShowInTaskbar = false,
               FormBorderStyle = FormBorderStyle.FixedToolWindow,
               Opacity = 0,
               StartPosition = FormStartPosition.Manual,
               Location = new Point(-32000, -32000),
               Size = new Size(1, 1)
            };

            HiddenContextForm.Load += (_, _) =>
            {
               // Arm immediately; you could add a 2s delay if you want.
               _hook.Input += OnAnyInput;
               _hook.KeyEvent += OnKeyEvent;
               _hook.Start();
            };

            HiddenContextForm.FormClosing += (_, _) =>
            {
               try { _hook.Stop(); } catch { /* ignore */ }
               foreach (var f in _forms)
               {
                  try { f.Close(); } catch { /* ignore */ }
               }
            };

            if (AutoExitSeconds > 0)
            {
               _autoExitTimer.Tick += (_, _) =>
               {
                  if (_triggered && (DateTime.UtcNow - _triggeredAt).TotalSeconds >= AutoExitSeconds)
                     Exit();
               };
               _autoExitTimer.Start();
            }
         }

         private void OnKeyEvent(object? sender, GlobalInputHook.KeyInfo e)
         {
            // Detect Ctrl+Alt+Shift+Q anytime
            if (e is { IsKeyDown: true, Key: ExitKey, Ctrl: true, Alt: true, Shift: true })
            {
               Exit();
            }
         }

         private async void OnAnyInput(object? sender, EventArgs e)
         {
            try
            {
               if (!_armed || _triggered) return;

               _triggered = true;
               _armed = false;
               _triggeredAt = DateTime.UtcNow;

               await ShowScreens();
            }
#pragma warning disable CS0168 // Variable is declared but never used
            catch (Exception ex)
#pragma warning restore CS0168 // Variable is declared but never used
            {
               //throw ex;
            }
         }

         private async Task ShowScreens()
         {
            SystemSounds.Asterisk.Play();
            await Task.Delay(120);
            SystemSounds.Exclamation.Play();
            await Task.Delay(120);
            SystemSounds.Hand.Play();

            // Create a full-screen overlay on every monitor.
            // Primary: BSOD with glitch prelude
            // Others: black screen

            var screens = Screen.AllScreens;

            foreach (var s in screens)
            {
               Form f = s.Primary
                   ? new BsodForm(() => Exit(), exitHint: "Ctrl+Alt+Shift+Q")
                   : new BlackoutForm(() => Exit());

               f.StartPosition = FormStartPosition.Manual;
               f.Bounds = s.Bounds;
               f.TopMost = true;
               f.ShowInTaskbar = false;
               f.FormBorderStyle = FormBorderStyle.None;

               // Keep focus-stealing minimal, but we do want it on top.
               f.Shown += (_, _) => f.Activate();

               _forms.Add(f);
            }

            // Hide cursor for effect; restore on exit
            Cursor.Hide();

            // Show all overlays
            foreach (var f in _forms)
               f.Show();
         }

         private void Exit()
         {
            try { Cursor.Show(); } catch { /* ignore */ }

            foreach (var f in _forms)
            {
               try { f.Close(); } catch { /* ignore */ }
            }
            _forms.Clear();

            try { HiddenContextForm.Close(); } catch { /* ignore */ }
         }
      }

      /// <summary>
      /// Base form for glitch and BSOD overlays. Handles the initial glitch effect and then transitions to the second stage (either BSOD or blackout).
      /// </summary>
      private abstract class GlitchForm : Form
      {
         private readonly Timer _timer = new() { Interval = 16 }; // ~60fps
         private int _phase = 0;
         private readonly Random _rng = new();
         private DateTime _start;
         private protected float Progress = 0f;
         private const int MinInterval = 16; // Minimal interval in milliseconds
         private const int MaxInterval = 192; // Maximal interval in milliseconds
         private readonly Action _onExit;

         [DllImport("user32.dll")]
         private static extern bool LockWorkStation();

         /// <summary>
         /// Initializes a new instance of the GlitchForm class with custom exit handling. Sets up the form's double
         /// buffering and timer-driven animation sequence.
         /// </summary>
         /// <remarks>The form uses a timer to manage a multi-phase animation sequence, including
         /// randomized intervals for visual effects. The timer is started when the form is shown and stopped when the
         /// form is closing. Double buffering is enabled to reduce flicker during rendering.</remarks>
         /// <param name="onExit">An action to be invoked when the form exits. Use this to perform cleanup or trigger additional logic upon
         /// form closure.</param>
         protected GlitchForm(Action onExit)
         {
            DoubleBuffered = true;
            _onExit = onExit;

            Shown += (_, _) =>
            {
               _start = DateTime.UtcNow;
               _timer.Tick += (_, _) =>
               {
                  var t = (DateTime.UtcNow - _start).TotalSeconds;

                  if (_phase == 0)
                  {
                     if (t > 2)
                     {
                        _phase = 1;
                        _start = DateTime.UtcNow;
                        _screenBackground = null;
                     }
                  }
                  else if (_phase == 1)
                  {
                     // Progress ramps up to 100% in ~8–14s randomized
                     var speed = 6.0 + _rng.NextDouble() * 5.0; // 6–11 %/s
                     var p = Progress + (float)(speed * (_timer.Interval / 1000.0));
                     Progress = Math.Min(100f, p);
                     if (p > 100f)
                     {
                        _phase = 2;
                        _start = DateTime.UtcNow;
                        _screenBackground = CaptureScreen();
                     }
                  }
                  else if (_phase == 2)
                  {
                     if (t > 2)
                     {
                        _phase = 3;
                        _start = DateTime.UtcNow;
                        _screenBackground = null;
                     }
                  }

                  Invalidate();

                  // Set a new random interval for the next tick to create a more chaotic glitch effect
                  _timer.Interval = _rng.Next(MinInterval, MaxInterval);
               };

               // Start the timer with an initial random interval to avoid a predictable pattern
               _timer.Interval = _rng.Next(MinInterval, MaxInterval);
               _timer.Start();
            };

            FormClosing += (_, _) => _timer.Stop();
         }

         /// <summary>
         /// Gets the parameters required to create the window for this control.
         /// </summary>
         /// <remarks>The returned parameters configure the window as a tool window, which prevents it
         /// from appearing in the Alt-Tab dialogue. This property is typically overridden to customize window creation
         /// behaviour for specialized controls.</remarks>
         protected override CreateParams CreateParams
         {
            get
            {
               var cp = base.CreateParams;
               // Tool window (no Alt-Tab), and keep it smooth
               cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW (hide from Alt-Tab)
               return cp;
            }
         }

         private Bitmap? _screenBackground;

         /// <summary>
         /// Handles the Shown event of the form to capture the current screen contents as a bitmap image for use in the glitch effect.
         /// </summary>
         /// <param name="e"></param>
         protected override void OnShown(EventArgs e)
         {
            base.OnShown(e);
            _screenBackground = CaptureScreen();
         }
         /// <summary>
         /// Captures the current visual contents of the screen associated with this control as a bitmap image.
         /// </summary>
         /// <remarks>The returned bitmap can be used for further processing, saving, or display. This
         /// method captures the screen area corresponding to the control's screen, which may differ from the control's
         /// bounds if multiple screens are present.</remarks>
         /// <returns>A <see cref="Bitmap"/> containing the screenshot of the screen. The bitmap represents the entire area of
         /// the screen where this control is located.</returns>
         private Bitmap CaptureScreen()
         {
            var bounds = Screen.FromControl(this).Bounds;
            var bmp = new Bitmap(bounds.Width, bounds.Height);
            using (var g = Graphics.FromImage(bmp))
            {
               g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
            }
            return bmp;
         }

         /// <summary>
         /// Renders a visual glitch effect within the specified rectangle using the provided graphics context. The
         /// effect includes noise, scanlines, tearing, and occasional freeze-frame artifacts to simulate display
         /// corruption.
         /// </summary>
         /// <remarks>The glitch effect is dynamic and varies on each invocation, incorporating random
         /// elements such as noise density, scanline position, tearing bands, and freeze-frame blocks. This method is
         /// intended for visual applications where simulating display errors or digital distortion is desired. The
         /// method clears the drawing area before rendering the effect.</remarks>
         /// <param name="g">The graphics context used to draw the glitch effect. Must not be null.</param>
         /// <param name="r">The rectangle that defines the area in which the glitch effect is rendered.</param>
         private void DrawGlitch(Graphics g, Rectangle r)
         {
            // t = time in seconds since phase start, used to animate the effect over time
            var t = (DateTime.UtcNow - _start).TotalSeconds;

            // Draw the captured screen background if available; otherwise, fill with black. This serves as the base layer for the glitch effect.
            if (_screenBackground != null)
               g.DrawImage(_screenBackground, r);
            else g.Clear(Color.Black);

            // 1) static noise: random coloured pixels sprinkled across the screen, density scales with resolution
            var noiseCount = r.Width * r.Height / 250; // scale with resolution (tweak divisor for more/less noise)
            for (var i = 0; i < noiseCount; i++)
            {
               var x = _rng.Next(r.Left, r.Right);
               var y = _rng.Next(r.Top, r.Bottom);
               var a = _rng.Next(20, 90);
               using var b = new SolidBrush(Color.FromArgb(a, _rng.Next(256), _rng.Next(256), _rng.Next(256)));
               g.FillRectangle(b, x, y, 1, 1);
            }

            // 2) scanlines: a horizontal band that moves vertically over time, with a semi-transparent colour
            var bandY = (int)(t * 240 % r.Height);
            using (var band = new SolidBrush(Color.FromArgb(35, _rng.Next(256), _rng.Next(256), _rng.Next(256))))
            {
               g.FillRectangle(band, r.Left, r.Top + bandY, r.Width, Math.Max(8, r.Height / 120));
            }

            // 3) tearing: random horizontal bands shifted left or right, with "coloured noise" to mimic GPU artifacts
            var tears = 24 + _rng.Next(72);
            for (var i = 0; i < tears; i++)
            {
               var y = _rng.Next(r.Top, r.Bottom);
               var h = _rng.Next(2, 12);
               var shift = _rng.Next(-80, 80);

               // fake GPU artifact colour with some transparency
               var a = _rng.Next(1, 48);
               var c = Color.FromArgb(a, 128 + _rng.Next(128), 128 + _rng.Next(128), 128 + _rng.Next(128));
               using var b = new SolidBrush(c);

               // draw the shifted band
               g.FillRectangle(b, r.Left + shift, y, r.Width, h);

               // add some extra "coloured noise" to the band to make it look more like a GPU artifact; only on some bands for variety
               if (_rng.NextDouble() < 0.35)
               {
                  using var br = new SolidBrush(Color.FromArgb(a / 2, _rng.Next(256), _rng.Next(256), _rng.Next(256)));
                  using var bg = new SolidBrush(Color.FromArgb(a / 2, _rng.Next(256), _rng.Next(256), _rng.Next(256)));
                  using var bb = new SolidBrush(Color.FromArgb(a / 2, _rng.Next(256), _rng.Next(256), _rng.Next(256)));

                  g.FillRectangle(br, r.Left + shift + 6, y, r.Width, h);
                  g.FillRectangle(bg, r.Left + shift - 4, y + 1, r.Width, h);
                  g.FillRectangle(bb, r.Left + shift + 1, y - 1, r.Width, h);
               }
            }

            // 4) freeze frame: occasionally draw a semi-transparent block that looks like a frozen artifact; only on some frames for variety
            if (_rng.NextDouble() < 0.15)
            {
               var y = _rng.Next(r.Top, r.Bottom - 1);
               var h = _rng.Next(40, 160);
               using var b = new SolidBrush(Color.FromArgb(120, _rng.Next(256), _rng.Next(256), _rng.Next(256)));
               g.FillRectangle(b, r.Left, y, r.Width, h);
            }
         }

         /// <summary>
         /// Performs the second stage of custom drawing within the specified rectangle using the provided graphics
         /// context.
         /// </summary>
         /// <remarks>Override this method to implement additional drawing logic after the initial stage.
         /// This method is typically called as part of a multi-stage rendering process.</remarks>
         /// <param name="g">The graphics context used to render drawing operations. Cannot be null.</param>
         /// <param name="r">The rectangle that defines the area in which the second stage drawing is performed.</param>
         private protected abstract void DrawSecondStage(Graphics g, Rectangle r);

         /// <summary>
         /// Paints the control's visual content using the specified graphics context.
         /// </summary>
         /// <remarks>This method is called during the control's paint event to render its appearance.
         /// Override this method to customize the control's drawing logic. Always call the base implementation to
         /// ensure proper painting behaviour.</remarks>
         /// <param name="e">A <see cref="PaintEventArgs"/> that provides the graphics context and clipping rectangle for painting.</param>
         protected override void OnPaint(PaintEventArgs e)
         {
            base.OnPaint(e);

            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;

            switch (_phase)
            {
               case 0:
                  DrawGlitch(g, ClientRectangle);
                  break;
               case 1:
                  DrawSecondStage(g, ClientRectangle);
                  break;
               case 2:
                  DrawGlitch(g, ClientRectangle);
                  break;
               case 3:
                  LockWorkStation();
                  _onExit?.Invoke();
                  break;
            }
         }
      }

      /// <summary>
      /// Provides a specialized form that displays a solid black background, typically used to create a blackout visual
      /// effect in the application.
      /// </summary>
      /// <remarks>This form is intended for scenarios where a complete blackout overlay is required, such
      /// as masking content or signalling a transition. The form inherits from GlitchForm and sets its background colour
      /// to black upon initialization.</remarks>
      private sealed class BlackoutForm : GlitchForm
      {
         /// <summary>
         /// Initializes a new instance of the BlackoutForm class with the specified exit action.
         /// </summary>
         /// <param name="onExit">The action to execute when the form exits. Cannot be null.</param>
         public BlackoutForm(Action onExit) : base(onExit)
         {
            BackColor = Color.Black;
         }

         /// <summary>
         /// Renders the second stage of the drawing sequence using a black fill within the specified area.
         /// </summary>
         /// <param name="g">The graphics surface on which the drawing is performed. Cannot be null.</param>
         /// <param name="r">The rectangle that defines the area to be filled during the second stage.</param>
         private protected override void DrawSecondStage(Graphics g, Rectangle r) => DrawBlack(g, r);
         /// <summary>
         /// Draws a black rectangle within the specified area on the provided graphics surface.
         /// </summary>
         /// <param name="g">The graphics surface on which to draw the rectangle. Cannot be null.</param>
         /// <param name="r">The area, in pixels, where the black rectangle will be drawn.</param>
         private void DrawBlack(Graphics g, Rectangle r)
         {
            //nop
         }
      }

      /// <summary>
      /// Represents a form that simulates a Windows blue screen of death (BSOD) display, including error information
      /// and optional QR code imagery.
      /// </summary>
      /// <remarks>BsodForm is intended for use in applications that require a visual imitation of the
      /// Windows BSOD for demonstration or entertainment purposes. The form displays a styled error message, progress
      /// indicator, and optionally a QR code image if available in the application directory. The form disposes of the
      /// QR code image resource when closing to prevent memory leaks. This type is sealed and cannot be
      /// inherited.</remarks>
      private sealed class BsodForm : GlitchForm
      {
         private readonly string _exitHint;
         private readonly Image? _qrImage;

         /// <summary>
         /// Initializes a new instance of the BsodForm class with a specified exit action and exit hint message.
         /// </summary>
         /// <remarks>The form attempts to load a QR code image from the application's base directory. If
         /// the image is unavailable or fails to load, an error message is shown to the user. The form's background
         /// colour is set to resemble the Windows 10 BSOD. The QR code image is disposed when the form is
         /// closed.</remarks>
         /// <param name="onExit">The action to execute when the form is closed. Used to handle application exit or cleanup logic.</param>
         /// <param name="exitHint">The message displayed to the user as a hint or instruction for exiting the form.</param>
         public BsodForm(Action onExit, string exitHint) : base(onExit)
         {
            _exitHint = exitHint;
            BackColor = Color.FromArgb(0, 120, 215); // classic-ish Win10 BSOD blue

            var qrPath = Path.Combine(AppContext.BaseDirectory, "qrcode.png");
            if (File.Exists(qrPath))
            {
               try
               {
                  _qrImage = Image.FromFile(qrPath);
               }
               catch { /* ignore */ }
            }
            else
            {
               _qrImage = null;
            }

            FormClosing += (_, _) => _qrImage?.Dispose();
         }

         /// <summary>
         /// Renders the second stage of the drawing sequence using the specified graphics context and bounding
         /// rectangle.
         /// </summary>
         /// <param name="g">The graphics context used to perform drawing operations.</param>
         /// <param name="r">The bounding rectangle that defines the area in which to render the second stage.</param>
         private protected override void DrawSecondStage(Graphics g, Rectangle r) => DrawBsod(g, r);
         /// <summary>
         /// Draws a simulated Windows blue screen of death (BSOD) within the specified rectangle using the provided
         /// graphics context.
         /// </summary>
         /// <remarks>The appearance of the BSOD, including font sizes and layout, is scaled based on the
         /// resolution of the specified rectangle. If a QR code image is available, it is included in the rendered
         /// output. This method does not modify the state of the graphics context outside the specified
         /// rectangle.</remarks>
         /// <param name="g">The graphics context used to render the BSOD elements.</param>
         /// <param name="r">The rectangle that defines the area in which the BSOD is drawn.</param>
         private void DrawBsod(Graphics g, Rectangle r)
         {
            g.Clear(Color.FromArgb(0, 120, 215));

            // Scale fonts roughly with resolution
            var scale = Math.Max(1f, Math.Min(r.Width / 1920f, r.Height / 1080f));

            using var emojiFont = new Font("Segoe UI Emoji", 150f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            using var bigFont = new Font("Segoe UI", 40f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            using var medFont = new Font("Segoe UI", 25f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            using var smallFont = new Font("Segoe UI", 20f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            using var tinyFont = new Font("Segoe UI", 16f * scale, FontStyle.Regular, GraphicsUnit.Pixel);

            using var white = new SolidBrush(Color.White);

            var x = (int)(120 * scale);
            var y = (int)(90 * scale);

            g.DrawString(":( ", emojiFont, white, x, y);
            y += (int)(200 * scale);

            x += (int)(30 * scale);

            // Fake message:
            g.DrawString("Your PC ran into a problem and needs to restart.", bigFont, white, x, y);
            y += (int)(60 * scale);
            g.DrawString("We're just collecting some error info, and then we’ll", bigFont, white, x, y);
            y += (int)(60 * scale);
            g.DrawString("restart for you.", bigFont, white, x, y);
            y += (int)(100 * scale);

            // Fake progress:
            g.DrawString($"{(int)Progress}% complete", bigFont, white, x, y);
            y += (int)(120 * scale);

            if (_qrImage != null)
            {
               x += (int)(10 * scale);
               var imgScale = Math.Max(1f, Math.Min(r.Width / 1920f, r.Height / 1080f));

               var qrSize = (int)(230 * imgScale);

               g.DrawImage(_qrImage, x, y, qrSize, qrSize);

               y -= (int)(8 * scale);
               x += (int)(250 * scale);
            }

            // Fake URL:
            g.DrawString("For more information about this issue and possible fixes, visit", medFont, white, x, y);
            y += (int)(40 * scale);
            g.DrawString("https://www.windows.com/stopcode", medFont, white, x, y);
            y += (int)(80 * scale);

            // Fake stop code:
            g.DrawString("If you call a support person, give them this info:", smallFont, white, x, y);
            y += (int)(40 * scale);
            g.DrawString("stop code: KERNEL_SECURITY_CHECK_FAILURE", smallFont, white, x, y);
            y += (int)(80 * scale);

            if (_qrImage != null)
               x -= (int)(250 * scale);

            // Subtle hint (optional) – you can delete this line if you want it “purer”.
            //using var hintBrush = new SolidBrush(Color.FromArgb(16, 255, 255, 255));//(0, 120, 215)
            //g.DrawString($"(Exit: {_exitHint})", tinyFont, hintBrush, x, r.Bottom - (int)(60 * scale));
         }
      }

      // -------------------------
      // Global low-level hooks
      // -------------------------

      /// <summary>
      /// Provides a global low-level input hook for monitoring keyboard and mouse activity across the entire system.
      /// </summary>
      /// <remarks>Use this class to detect input events regardless of which application is active. The hook
      /// must be started with the Start method and stopped with the Stop method. This class is intended for scenarios
      /// where application-wide input monitoring is required, such as implementing activity detection or custom global
      /// shortcuts. The class is not thread-safe and should be used from a single thread. Proper disposal is required
      /// to release system resources.</remarks>
      private sealed class GlobalInputHook : IDisposable
      {
         public event EventHandler? Input; // any key/mouse activity
         public event EventHandler<KeyInfo>? KeyEvent;

         private IntPtr _kbdHook = IntPtr.Zero;
         private IntPtr _mouseHook = IntPtr.Zero;

         private HookProc? _kbdProc;
         private HookProc? _mouseProc;

         /// <summary>
         /// Initializes and activates global keyboard and mouse hooks for the current process.
         /// </summary>
         /// <remarks>This method should be called only once per process to avoid multiple hook
         /// registrations. Subsequent calls have no effect if hooks are already active. Hooks are used to intercept
         /// keyboard and mouse input at a low level.</remarks>
         /// <exception cref="System.ComponentModel.Win32Exception">Thrown if the keyboard or mouse hook cannot be set due to a Windows API error.</exception>
         public void Start()
         {
            if (_kbdHook != IntPtr.Zero || _mouseHook != IntPtr.Zero)
               return;

            _kbdProc = KeyboardHookCallback;
            _mouseProc = MouseHookCallback;

            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule!;
            var hMod = GetModuleHandle(curModule.ModuleName);

            _kbdHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbdProc, hMod, 0);
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);

            if (_kbdHook == IntPtr.Zero || _mouseHook == IntPtr.Zero)
               throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Failed to set hook(s).");
         }

         /// <summary>
         /// Releases any active keyboard and mouse hooks, stopping the interception of input events.
         /// </summary>
         /// <remarks>Call this method to cleanly detach hooks previously set by the instance. After
         /// calling, input events will no longer be intercepted by this object. This method is safe to call multiple
         /// times; subsequent calls have no effect if hooks are already released.</remarks>
         public void Stop()
         {
            if (_kbdHook != IntPtr.Zero)
            {
               UnhookWindowsHookEx(_kbdHook);
               _kbdHook = IntPtr.Zero;
            }
            if (_mouseHook != IntPtr.Zero)
            {
               UnhookWindowsHookEx(_mouseHook);
               _mouseHook = IntPtr.Zero;
            }
         }

         /// <summary>
         /// Releases all resources used by the current instance.
         /// </summary>
         /// <remarks>Call this method when you are finished using the instance to ensure that any
         /// underlying resources are properly released. After calling Dispose, the instance should not be used
         /// further.</remarks>
         public void Dispose()
         {
            Stop();
            GC.SuppressFinalize(this);
         }

         // --- Hook callbacks ---

         /// <summary>
         /// Processes low-level keyboard input events and forwards them to registered event handlers.
         /// </summary>
         /// <remarks>This method is intended to be used as a callback for a Windows keyboard hook. It
         /// raises keyboard-related events for subscribers and should be called only from the context of a hook
         /// procedure. The method does not filter or block keyboard input; it always passes the event to the next
         /// hook.</remarks>
         /// <param name="nCode">A code that indicates whether the hook procedure should process the message. A non-negative value means the
         /// message should be handled.</param>
         /// <param name="wParam">A pointer to the message identifier, specifying the type of keyboard event (such as key down or key up).</param>
         /// <param name="lParam">A pointer to a structure containing information about the keyboard event, including the virtual key code
         /// and other details.</param>
         /// <returns>A pointer to the result of calling the next hook procedure in the chain. This ensures that other hooks
         /// receive the keyboard event.</returns>
         private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
         {
            if (nCode >= 0)
            {
               var msg = wParam.ToInt32();
               var isKeyDown = msg is WM_KEYDOWN or WM_SYSKEYDOWN;

               var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
               var key = (Keys)kb.vkCode;

               // modifier state
               var ctrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
               var alt = (GetKeyState(VK_MENU) & 0x8000) != 0;
               var shift = (GetKeyState(VK_SHIFT) & 0x8000) != 0;

               KeyEvent?.Invoke(this, new KeyInfo(key, isKeyDown, ctrl, alt, shift));

               // Any keyboard activity counts as input
               if (isKeyDown)
                  Input?.Invoke(this, EventArgs.Empty);
            }
            return CallNextHookEx(_kbdHook, nCode, wParam, lParam);
         }

         /// <summary>
         /// Processes mouse hook events and invokes input handling when a mouse button is pressed.
         /// </summary>
         /// <remarks>This method only triggers input handling for mouse button down events. Other mouse
         /// activity is passed to the next hook without invoking input handling.</remarks>
         /// <param name="nCode">A code that indicates whether the hook procedure should process the event. A non-negative value means the
         /// event should be handled.</param>
         /// <param name="wParam">A pointer to information about the mouse message, typically identifying the type of mouse event.</param>
         /// <param name="lParam">A pointer to a structure containing details about the mouse event, such as cursor position and button
         /// state.</param>
         /// <returns>A pointer to the result of calling the next hook procedure in the chain. This allows normal processing of
         /// mouse events to continue.</returns>
         private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
         {
            if (nCode >= 0)
            {
               // Any mouse activity counts as input:
               //Input?.Invoke(this, EventArgs.Empty);

               var msg = wParam.ToInt32();

               // react ONLY to button down events to avoid excessive triggering from mouse move/wheel/etc
               if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN)
               {
                  Input?.Invoke(this, EventArgs.Empty);
               }
            }
            return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
         }

         public readonly record struct KeyInfo(Keys Key, bool IsKeyDown, bool Ctrl, bool Alt, bool Shift);

         // --- WinAPI ---
         private const int WH_KEYBOARD_LL = 13;
         private const int WH_MOUSE_LL = 14;

         private const int WM_KEYDOWN = 0x0100;
         private const int WM_SYSKEYDOWN = 0x0104;

         private const int VK_SHIFT = 0x10;
         private const int VK_CONTROL = 0x11;
         private const int VK_MENU = 0x12; // Alt

         private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

         [StructLayout(LayoutKind.Sequential)]
         private struct KBDLLHOOKSTRUCT
         {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
         }

         [DllImport("user32.dll", SetLastError = true)]
         private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

         [DllImport("user32.dll", SetLastError = true)]
         private static extern bool UnhookWindowsHookEx(IntPtr hhk);

         [DllImport("user32.dll", SetLastError = true)]
         private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

         [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
         private static extern IntPtr GetModuleHandle(string? lpModuleName);

         [DllImport("user32.dll")]
         private static extern short GetKeyState(int nVirtKey);
      }
   }
}