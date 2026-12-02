// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Visualisation;
using osu.Framework.Input;
using osu.Framework.Input.Bindings;
using osu.Framework.Input.Events;
using osu.Framework.Input.Handlers;
using osu.Framework.Platform;
using osu.Framework.Platform.SDL3;
using osuTK;
using ScreenshotImage = SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>;

namespace osu.Framework.Graphics.Containers
{
    public partial class ExternalWindowContainer : BufferedContainer<Drawable>, IBufferedDrawNodeClipBoundary
    {
        [Cached(typeof(TextInputSource))]
        private readonly AuxiliaryWindowTextInputSource textInputSource = new AuxiliaryWindowTextInputSource();

        private readonly AuxiliaryInputManager inputManager;
        private DrawVisualiser? drawVisualiser;

        private GameHost host = null!;
        private SDL3Window primaryWindow = null!;
        private IAuxiliaryPresentationRenderer presentationRenderer = null!;
        private AuxiliaryWindowContext? windowContext;
        private CompositeDrawable? subscribedParent;
        private Vector2I? lastResizeCorrectionTarget;
        private int windowCreationPending;
        private int closing;

        protected override bool ComputeIsMaskedAway(RectangleF maskingBounds) => false;

        internal override bool DrawToMainBackbuffer => false;

        private Vector2? presentationFrameBufferSize;
        private IFrameBuffer? lastPresentedFrameBuffer;
        private AuxiliaryWindowContext? lastPresentedWindow;

        internal override Vector2? PresentationFrameBufferSize => presentationFrameBufferSize;

        protected override void Update()
        {
            base.Update();

            // Pixel size may change without a logical resize when crossing displays with different DPI.
            Vector2I? clientSize = Volatile.Read(ref windowContext)?.ClientSize;
            Vector2? size = clientSize is { X: > 0, Y: > 0 } pixels ? new Vector2(pixels.X, pixels.Y) : null;
            if (size == presentationFrameBufferSize)
                return;

            presentationFrameBufferSize = size;
            ForceRedraw();
        }

        internal override void OnFrameBufferDrawn(IFrameBuffer frameBuffer)
        {
            lastPresentedFrameBuffer = frameBuffer;
            lastPresentedWindow = Volatile.Read(ref windowContext);
            presentationRenderer.SetAuxiliaryPresentationSource(frameBuffer);
        }

        /// <summary>
        /// Captures the content framebuffer of the external window. The caller owns the image.
        /// </summary>
        public async Task<ScreenshotImage> TakeScreenshotAsync(CancellationToken cancellationToken = default)
        {
            var context = Volatile.Read(ref windowContext);
            if (context == null || context.IsClosing)
                throw new InvalidOperationException("The external window is not open.");

            var completion = new TaskCompletionSource<ScreenshotImage>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var token = timeout.Token;
            using var registration = token.Register(() => completion.TrySetCanceled(token));

            host.DrawThread.Scheduler.Add(() =>
            {
                if (completion.Task.IsCompleted)
                    return;

                try
                {
                    if (Volatile.Read(ref windowContext) != context || context.IsClosing || lastPresentedWindow != context || lastPresentedFrameBuffer == null)
                        throw new InvalidOperationException("The external window does not have a rendered frame yet.");

                    var image = host.Renderer.ExtractFrameBufferData(lastPresentedFrameBuffer)
                                ?? throw new InvalidOperationException("The renderer could not capture the external window.");

                    if (!completion.TrySetResult(image))
                        image.Dispose();
                }
                catch (Exception error)
                {
                    completion.TrySetException(error);
                }
            });

            return await completion.Task.ConfigureAwait(false);
        }

        protected override Container<Drawable> Content => inputManager;

        public bool IsExternalWindowOpen => Volatile.Read(ref windowContext) is { IsClosing: false };

        public string WindowTitle { get; set; } = "External Window";

        /// <summary>
        /// Invoked on the update thread when the user requests to close the external window.
        /// Return <see langword="true"/> to block closing, or <see langword="false"/> to allow it.
        /// </summary>
        /// <remarks>
        /// When <see langword="null"/>, closing is allowed.
        /// This callback is not invoked when the container expires or is disposed programmatically.
        /// </remarks>
        public Func<bool>? OnExit { get; set; }

        public ExternalWindowContainer()
            : base(clipToRootNode: false)
        {
            inputManager = new AuxiliaryInputManager(toggleExternalDrawVisualiser);
            InternalChild = inputManager;

            Size = new Vector2(800, 600);
            updateInputSizingPolicy();

            AlwaysPresent = true;
        }

        protected override void OnSizingChanged()
        {
            base.OnSizingChanged();

            updateInputSizingPolicy();
        }

        public override Axes RelativeSizeAxes
        {
            get => Axes.None;
            set
            {
                if (value != Axes.None)
                {
                    throw new InvalidOperationException(
                        $"{nameof(ExternalWindowContainer)} does not support relative sizing.");
                }

                base.RelativeSizeAxes = Axes.None;
            }
        }

        [BackgroundDependencyLoader]
        private void load(GameHost gameHost)
        {
            if (!osu.Framework.FrameworkEnvironment.UseSDL3 ||
                gameHost.Window is not SDL3Window sdlWindow ||
                gameHost.Renderer is not IAuxiliaryPresentationRenderer auxiliaryPresentationRenderer ||
                !auxiliaryPresentationRenderer.SupportsAuxiliarySurface(((IWindow)sdlWindow).GraphicsSurface))
            {
                throw new NotSupportedException("External windows require SDL3 and a renderer that supports auxiliary presentation.");
            }

            host = gameHost;
            primaryWindow = sdlWindow;
            presentationRenderer = auxiliaryPresentationRenderer;
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            subscribedParent = Parent;

            if (subscribedParent != null)
            {
                subscribedParent.ChildDied += onParentChildDied;
                subscribedParent.ChildBecameAlive += onParentChildBecameAlive;
            }

            createAuxiliaryWindow();
        }

        private void createAuxiliaryWindow()
        {
            if (Volatile.Read(ref closing) != 0 ||
                Volatile.Read(ref windowContext) != null ||
                Interlocked.CompareExchange(ref windowCreationPending, 1, 0) != 0)
            {
                return;
            }

            Vector2I logicalSize = toLogicalWindowSize(DrawSize);
            var size = new System.Drawing.Size(logicalSize.X, logicalSize.Y);

            primaryWindow.CreateSiblingWindow(WindowTitle, size, nativeWindow =>
            {
                Interlocked.Exchange(ref windowCreationPending, 0);

                if (Volatile.Read(ref closing) != 0 || !IsAlive)
                {
                    nativeWindow.Dispose();
                    return;
                }

                nativeWindow.Show();
                var context = new AuxiliaryWindowContext(host, nativeWindow);

                try
                {
                    presentationRenderer.RegisterAuxiliaryWindow(context);
                }
                catch
                {
                    context.Dispose();
                    throw;
                }

                Scheduler.Add(() => attachAuxiliaryWindow(context), false);
            });
        }

        private void attachAuxiliaryWindow(AuxiliaryWindowContext context)
        {
            if (Volatile.Read(ref closing) != 0 ||
                !IsAlive ||
                context.IsClosing ||
                Interlocked.CompareExchange(ref windowContext, context, null) != null)
            {
                presentationRenderer.UnregisterAuxiliaryWindow(context, context.Dispose);
                return;
            }

            inputManager.SetWindow(context);
            textInputSource.Attach(context, rectangle =>
                ToLocalSpace(new Quad(rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height)).AABBFloat);
            context.LogicalSizeChanged += onNativeLogicalSizeChanged;
            context.CloseRequested += onWindowCloseRequested;

            lastResizeCorrectionTarget = null;
            updateAuxiliaryWindowSize();
        }

        private void onNativeLogicalSizeChanged(Vector2I newSize)
            => Scheduler.Add(() => handleNativeLogicalSizeChanged(newSize), false);

        private void handleNativeLogicalSizeChanged(Vector2I newSize)
        {
            if (newSize.X <= 0 || newSize.Y <= 0)
                return;

            Axes autoSizeAxes = AutoSizeAxes;

            if ((autoSizeAxes & Axes.X) == 0)
                Width = newSize.X;

            if ((autoSizeAxes & Axes.Y) == 0)
                Height = newSize.Y;

            Vector2I requestedSize = toLogicalWindowSize(DrawSize);
            bool autoSizedSizeMismatch =
                ((autoSizeAxes & Axes.X) != 0 && newSize.X != requestedSize.X) ||
                ((autoSizeAxes & Axes.Y) != 0 && newSize.Y != requestedSize.Y);
            AuxiliaryWindowContext? context = Volatile.Read(ref windowContext);
            context?.ObserveLogicalSize(newSize, !autoSizedSizeMismatch);

            if (!autoSizedSizeMismatch)
            {
                lastResizeCorrectionTarget = null;
                return;
            }

            // A window manager may ignore native size constraints. Avoid repeatedly issuing the same correction
            // if it continues reporting a size that differs from the auto-sized Drawable layout.
            if (lastResizeCorrectionTarget == requestedSize)
                return;

            lastResizeCorrectionTarget = requestedSize;
            context?.UpdateLogicalSize(requestedSize, getFixedLogicalSize(requestedSize), true);
        }

        protected override void UpdateAfterAutoSize()
        {
            base.UpdateAfterAutoSize();
            updateAuxiliaryWindowSize();
        }

        private void updateInputSizingPolicy()
        {
            Axes autoSizeAxes = AutoSizeAxes;
            applySizingPolicy(inputManager, autoSizeAxes);
            inputManager.ApplySizingPolicy(autoSizeAxes);
        }

        private void updateAuxiliaryWindowSize(bool forceResize = false)
        {
            AuxiliaryWindowContext? context = Volatile.Read(ref windowContext);
            if (context == null)
                return;

            Vector2I logicalSize = toLogicalWindowSize(DrawSize);
            context.UpdateLogicalSize(logicalSize, getFixedLogicalSize(logicalSize), forceResize);
        }

        private static void applySizingPolicy(Container<Drawable> drawable, Axes autoSizeAxes)
        {
            drawable.RelativeSizeAxes &= ~autoSizeAxes;
            drawable.AutoSizeAxes = autoSizeAxes;
            drawable.RelativeSizeAxes = Axes.Both & ~autoSizeAxes;
        }

        private Vector2I getFixedLogicalSize(Vector2I logicalSize)
        {
            Axes autoSizeAxes = AutoSizeAxes;
            return new Vector2I(
                (autoSizeAxes & Axes.X) != 0 ? logicalSize.X : 0,
                (autoSizeAxes & Axes.Y) != 0 ? logicalSize.Y : 0);
        }

        private static Vector2I toLogicalWindowSize(Vector2 size)
            => new Vector2I(Math.Max(1, (int)MathF.Ceiling(size.X)), Math.Max(1, (int)MathF.Ceiling(size.Y)));

        private void onWindowCloseRequested()
            => Scheduler.Add(() =>
            {
                if (OnExit?.Invoke() == true)
                    return;

                Volatile.Read(ref windowContext)?.BeginClose();
                Expire();
            }, false);

        private void onParentChildDied(Drawable child)
        {
            if (child == this)
                releaseAuxiliaryWindow();
        }

        private void onParentChildBecameAlive(Drawable child)
        {
            if (child == this && Volatile.Read(ref windowContext) == null && Volatile.Read(ref closing) == 0)
                Scheduler.Add(createAuxiliaryWindow, false);
        }

        private void releaseAuxiliaryWindow()
        {
            AuxiliaryWindowContext? context = Interlocked.Exchange(ref windowContext, null);
            if (context == null)
                return;

            context.LogicalSizeChanged -= onNativeLogicalSizeChanged;
            context.CloseRequested -= onWindowCloseRequested;
            lastResizeCorrectionTarget = null;
            context.BeginClose();

            inputManager.SetWindow(null);
            textInputSource.Detach();
            presentationRenderer.UnregisterAuxiliaryWindow(context, context.Dispose);
        }

        protected override void Dispose(bool isDisposing)
        {
            Interlocked.Exchange(ref closing, 1);
            releaseAuxiliaryWindow();

            if (subscribedParent != null)
            {
                subscribedParent.ChildDied -= onParentChildDied;
                subscribedParent.ChildBecameAlive -= onParentChildBecameAlive;
                subscribedParent = null;
            }

            base.Dispose(isDisposing);
        }

        private enum ExternalWindowFrameworkAction
        {
            ToggleDrawVisualiser
        }

        private void toggleExternalDrawVisualiser()
        {
            if (drawVisualiser == null)
            {
                inputManager.LoadDrawVisualiser(drawVisualiser = new AuxiliaryDrawVisualiser
                {
                    State = { Value = Visibility.Visible },
                    ToolPosition = new Vector2(20),
                });
            }
            else
            {
                drawVisualiser.ToggleVisibility();

                if (drawVisualiser.State.Value == Visibility.Visible)
                    inputManager.ChangeOverlayDepth(drawVisualiser, float.MinValue);
            }
        }

        private sealed partial class AuxiliaryInputManager : CustomInputManager
        {
            private readonly Container content = new Container { RelativeSizeAxes = Axes.Both };
            private readonly SafeAreaDefiningContainer contentRoot;
            private readonly PlatformActionContainer platformActionContainer;
            private readonly AuxiliaryWindowFrameworkActionContainer frameworkActionContainer;
            private AuxiliaryWindowContext? window;
            private AuxiliaryWindowInputHandler? handler;

            protected override Container<Drawable> Content => content;

            protected override bool ComputeIsMaskedAway(RectangleF maskingBounds) => false;

            protected override RectangleF ComputeChildMaskingBounds() => ScreenSpaceDrawQuad.AABBFloat;

            public override bool HandleHoverEvents => Volatile.Read(ref window)?.IsMouseInside == true;

            public AuxiliaryInputManager(Action toggleDrawVisualiser)
            {
                contentRoot = new BypassSafeAreaDefiningContainer()
                {
                    Name = "External SafeZone",
                    RelativeSizeAxes = Axes.Both,
                    Child = content,
                };

                frameworkActionContainer = new AuxiliaryWindowFrameworkActionContainer(toggleDrawVisualiser)
                {
                    Child = contentRoot,
                };
                platformActionContainer = new PlatformActionContainer { Child = frameworkActionContainer };
                AddInternal(platformActionContainer);
            }

            public void ApplySizingPolicy(Axes autoSizeAxes)
            {
                applySizingPolicy(platformActionContainer, autoSizeAxes);
                applySizingPolicy(frameworkActionContainer, autoSizeAxes);
                applySizingPolicy(contentRoot, autoSizeAxes);
                applySizingPolicy(content, autoSizeAxes);
            }

            public void LoadDrawVisualiser(DrawVisualiser visualiser)
            {
                LoadComponentAsync(visualiser, loadedVisualiser =>
                {
                    loadedVisualiser.BypassAutoSizeAxes = Axes.Both;
                    AddInternal(loadedVisualiser);
                    ChangeOverlayDepth(loadedVisualiser, float.MinValue);
                });
            }

            public void ChangeOverlayDepth(Drawable overlay, float depth)
                => ChangeInternalChildDepth(overlay, depth);

            public void SetWindow(AuxiliaryWindowContext? newWindow)
            {
                if (Volatile.Read(ref window) == newWindow)
                    return;

                if (handler != null)
                {
                    RemoveHandler(handler);
                    handler.Dispose();
                    handler = null;
                }

                Volatile.Write(ref window, newWindow);

                if (IsLoaded)
                    addInputHandler();
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();
                addInputHandler();
                dependencies.CacheAs<ISafeArea>(contentRoot);
            }

            private void addInputHandler()
            {
                AuxiliaryWindowContext? currentWindow = Volatile.Read(ref window);

                if (currentWindow == null || handler != null)
                    return;

                handler = new AuxiliaryWindowInputHandler(currentWindow, ToScreenSpace);
                AddHandler(handler);
            }

            private DependencyContainer dependencies = null!;

            protected override IReadOnlyDependencyContainer CreateChildDependencies(IReadOnlyDependencyContainer parent)
            {
                return dependencies = new DependencyContainer(base.CreateChildDependencies(parent));
            }

            private sealed partial class AuxiliaryWindowFrameworkActionContainer
                : KeyBindingContainer<ExternalWindowFrameworkAction>, IKeyBindingHandler<ExternalWindowFrameworkAction>
            {
                private readonly Action toggleDrawVisualiser;

                public override IEnumerable<IKeyBinding> DefaultKeyBindings => new[]
                {
                    new KeyBinding(new[] { InputKey.Control, InputKey.F1 }, ExternalWindowFrameworkAction.ToggleDrawVisualiser)
                };

                public AuxiliaryWindowFrameworkActionContainer(Action toggleDrawVisualiser)
                    : base(matchingMode: KeyCombinationMatchingMode.Exact)
                {
                    this.toggleDrawVisualiser = toggleDrawVisualiser;
                }

                public bool OnPressed(KeyBindingPressEvent<ExternalWindowFrameworkAction> e)
                {
                    if (e.Repeat || e.Action != ExternalWindowFrameworkAction.ToggleDrawVisualiser)
                        return false;

                    toggleDrawVisualiser();
                    return true;
                }

                public void OnReleased(KeyBindingReleaseEvent<ExternalWindowFrameworkAction> e)
                {
                }

                protected override bool Prioritised => true;
            }

            public partial class BypassSafeAreaDefiningContainer : SafeAreaDefiningContainer
            {
                public BypassSafeAreaDefiningContainer()
                    : base(new BindableSafeArea())
                {
                    RelativeSizeAxes = Axes.Both;
                }
            }
        }

        [DrawVisualiserHidden]
        private sealed partial class AuxiliaryDrawVisualiser : DrawVisualiser;

        private sealed class AuxiliaryWindowTextInputSource : TextInputSource
        {
            private AuxiliaryWindowContext? window;
            private Func<RectangleF, RectangleF> mapImeRectangle = static rectangle => rectangle;

            public void Attach(AuxiliaryWindowContext newWindow, Func<RectangleF, RectangleF> mapImeRectangle)
            {
                Detach();
                window = newWindow;
                this.mapImeRectangle = mapImeRectangle;
                window.TextInput += onTextInput;
                window.ImeComposition += onImeComposition;
            }

            public void Detach()
            {
                if (window == null)
                    return;

                window.TextInput -= onTextInput;
                window.ImeComposition -= onImeComposition;
                window = null;
                mapImeRectangle = static rectangle => rectangle;
            }

            public override void SetImeRectangle(RectangleF rectangle)
                => window?.SetImeRectangle(mapImeRectangle(rectangle));

            protected override void ActivateTextInput(TextInputProperties properties)
                => window?.StartTextInput(properties);

            protected override void EnsureTextInputActivated(TextInputProperties properties)
                => window?.StartTextInput(properties);

            protected override void DeactivateTextInput()
                => window?.StopTextInput();

            public override void ResetIme()
            {
                base.ResetIme();
                window?.ResetIme();
            }

            private void onTextInput(string text)
            {
                if (ImeActive)
                    TriggerImeResult(text);
                else
                    TriggerTextInput(text);
            }

            private void onImeComposition(string text, int start, int length)
                => TriggerImeComposition(text, start, length);
        }
    }
}
