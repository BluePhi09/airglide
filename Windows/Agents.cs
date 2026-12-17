using System.Windows.Automation;
using System.Windows.Input;

namespace Airglide;

partial class Bar
{
    // The compact mark with its padding, the size placement and snapping work with.
    const double CompactWidth = 90;

    // Each agent has a separate HWND. Only the original window owns the tray
    // and hotkey, and starting another request never activates the new window.
    void ArrangeAgents()
    {
        var screen = desktop.Screen;
        double scale = Scale();
        double width = screen.Width / scale;
        double height = screen.Height / scale - 60;
        int columns = Math.Clamp((int)(width/410),1,agents.Count);
        int rows = (agents.Count+columns-1)/columns;
        double rowHeight = Math.Min(325,height/rows);
        for (int i=0; i<agents.Count; i++)
        {
            var agent = agents[i];
            int row = i/columns;
            int count = Math.Min(columns,agents.Count-row*columns);
            double cell = width/count;
            double center = screen.Left/scale + (i%columns+.5)*cell;
            double top = screen.Top/scale+8+row*rowHeight;
            if (agent.dock != null)
            {
                // A mark that was dragged somewhere stays docked there.
                var anchor = PanelPlacement.Downward(PanelPlacement.Anchor(agent.dock,agent.WorkArea(),CompactWidth));
                center = anchor.X;
                top = anchor.Y;
            }
            double oldCenter = agent.Left + agent.Width/2;
            agent.Width = Math.Min(1100,cell);
            agent.MaxHeight = Math.Max(120,row == rows-1 ? height-row*rowHeight : rowHeight);
            agent.Left = center-agent.Width/2;
            agent.Top = top;
            agent.draft.Width = Math.Clamp(agent.Width-235,80,340);
            agent.answer.MaxWidth = Math.Max(100,agent.Width-92);
            agent.review.MaxWidth = Math.Min(500,agent.Width-20);
            agent.Compose();
            if (!agent.IsVisible || agent.reserved) { if (agent == primary) agent.Appear(); }
            else if (oldCenter != center)
                Glide(agent.slide,TranslateTransform.XProperty,0,Motion.Panel,Math.Clamp(oldCenter-center,-cell*.30,cell*.30));
            agent.Refresh();
        }
    }

    // A request for review grows out of its top edge like the status strip.
    void AnimateReview()
    {
        review.RenderTransformOrigin = new(.5,0);
        review.RenderTransform = approvalScale;
        review.IsVisibleChanged += (_,_) =>
        {
            Refresh();
            if (!review.IsVisible) return;
            // A request for review grows out of its top edge like the status strip.
            Glide(review,OpacityProperty,1,Motion.Panel,0);
            foreach (var axis in new[]{ScaleTransform.ScaleXProperty,ScaleTransform.ScaleYProperty})
                if (Reduce) Settle(approvalScale,axis,1);
                else Glide(approvalScale,axis,1,Motion.Panel,Motion.BadgeScale);
        };
    }

    double Scale() => IsLoaded ? VisualTreeHelper.GetDpi(this).DpiScaleX :
        Forms.Screen.PrimaryScreen!.Bounds.Width / SystemParameters.PrimaryScreenWidth;

    // The part of this agent's display that is free of the taskbar, growing upward as placement expects.
    CGRect WorkArea()
    {
        var area = Forms.Screen.FromRectangle(desktop.Screen).WorkingArea;
        double scale = Scale();
        return PanelPlacement.Upward(new(area.Left/scale,area.Top/scale,area.Width/scale,area.Height/scale));
    }

    readonly ScaleTransform appear = new();
    readonly TranslateTransform slide = new();

    // A mark grows out of its top edge while it fades in.
    void Appear()
    {
        if (Reduce)
        {
            Settle(appear,ScaleTransform.ScaleXProperty,1);
            Settle(appear,ScaleTransform.ScaleYProperty,1);
        }
        else
        {
            Glide(appear,ScaleTransform.ScaleXProperty,1,Motion.Panel,Motion.AppearScale);
            Glide(appear,ScaleTransform.ScaleYProperty,1,Motion.Panel,Motion.AppearScale);
        }
        Glide(root,OpacityProperty,1,Motion.Panel,0);
    }

    readonly System.Windows.Shapes.Path pointer = Desktop.Arrow();
    readonly TranslateTransform travel = new();
    readonly TranslateTransform drift = new();
    readonly ScaleTransform hover = new();
    readonly ScaleTransform approvalScale = new();
    readonly ScaleTransform fieldScale = new();
    bool composed;

    // The command field sits under the mark and grows out of its own top edge.
    void Compose()
    {
        composer.Margin = new(0,Reduce ? 80 : 66,0,0);
        if (composed) return;
        composed = true;
        composer.VerticalAlignment = VerticalAlignment.Top;
        composer.RenderTransformOrigin = new(.5,0);
        composer.RenderTransform = fieldScale;
        // Folded, the field takes no room, so the status strip sits right under the mark.
        if (!expanded) composer.Visibility = Visibility.Collapsed;
    }

    (double x,double y)? rest;
    bool moving;

    Grid AgentSurface()
    {
        var layer = new Canvas { IsHitTestVisible=false };
        layer.Children.Add(pointer);
        pointer.Visibility = Visibility.Collapsed;
        pointer.RenderTransform = new TransformGroup { Children = { travel,drift } };
        root.RenderTransformOrigin = new(.5,0);
        root.RenderTransform = new TransformGroup { Children = { appear,slide } };
        // The mark is the Mac's size, so every offset around it is the Mac's too.
        logo.Resize(62);
        logo.RenderTransformOrigin = new(.5,.5);
        logo.RenderTransform = hover;
        launcher.RenderTransformOrigin = new(.5,0);
        launcher.VerticalAlignment = VerticalAlignment.Top;
        launcher.MouseEnter += (_,_) => Hover(true);
        launcher.MouseLeave += (_,_) => Hover(false);
        close.MouseEnter += (_,_) => UpdateClose();
        // The mouse reaches the close button by leaving the mark, so look again once it has arrived.
        close.MouseLeave += (_,_) => Dispatcher.BeginInvoke(UpdateClose);
        launcher.MouseLeave += (_,_) => Dispatcher.BeginInvoke(UpdateClose);
        close.Click += (_,_) => Minimize();
        launcher.PreviewMouseLeftButtonDown += (_,e) => press = Hand(e);
        launcher.PreviewMouseMove += (_,e) => Drag(e,false);
        launcher.PreviewMouseLeftButtonUp += (_,e) => Drag(e,true);
        launcher.LostMouseCapture += (_,_) => { if (dragging) EndDrag(); };
        launcher.ContextMenu = new ContextMenu();
        launcher.ContextMenuOpening += (_,_) => FillMarkMenu(launcher.ContextMenu);
        root.SizeChanged += (_,_) => UpdatePointer();
        answer.SizeChanged += (_,_) => UpdatePointer();
        IsVisibleChanged += (_,_) => UpdatePointer();
        MotionChanged += UpdatePointer;
        Closed += (_,_) =>
        {
            MotionChanged -= UpdatePointer;
            Circle(false);
            FrameClock.Remove(Carry);
        };
        desktop.FlightChanged = UpdatePointer;
        desktop.Origin = () => new Point(Left+Width/2+31,Top+49);
        Desktop.WarmGuidance();
        return new Grid { Children = {root,layer,close} };
    }

    void Hover(bool over)
    {
        double scale = over && !dragging && !Reduce ? Motion.HoverScale : 1;
        EaseOut(hover,ScaleTransform.ScaleXProperty,scale,Motion.HoverDuration);
        EaseOut(hover,ScaleTransform.ScaleYProperty,scale,Motion.HoverDuration);
        UpdateClose();
    }

    // The small close button at the lower left of the mark. Alone, the mark shows it under
    // the mouse. In a team every idle assistant keeps it, so any one can be dismissed.
    readonly ScaleTransform closeScale = new(Motion.CloseScale,Motion.CloseScale);
    readonly Button close = new()
    {
        Template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) },
        Content = new Grid
        {
            Width = 24, Height = 24, Background = Brushes.Transparent,
            Children =
            {
                new System.Windows.Shapes.Ellipse { Width = 17, Height = 17, Fill = Brushes.Black, Stroke = Brushes.White, StrokeThickness = 1 },
                new TextBlock { Text = "\uE711", FontFamily = new("Segoe MDL2 Assets"), FontSize = 8, Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            }
        },
        Cursor = Cursors.Hand, Focusable = false, Opacity = 0, IsHitTestVisible = false, RenderTransformOrigin = new(.5,.5),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new(0,32,72,0)
    };
    bool closing;

    bool ShowCloseAffordance
    {
        get
        {
            if (expanded || !IsVisible) return false;
            if (agents.Count > 1) return !worker.Busy && !review.IsVisible;
            return (launcher.IsMouseOver || close.IsMouseOver) && !dragging;
        }
    }

    void UpdateClose()
    {
        bool show = ShowCloseAffordance;
        string tip = agents.Count > 1 ? "Close "+(worker.Prompt.Length > 0 ? worker.Prompt : "this Airglide") : "Minimize Airglide";
        close.ToolTip = tip;
        AutomationProperties.SetName(close,tip);
        if (show == closing) return;
        closing = show;
        close.IsHitTestVisible = show;
        close.RenderTransform = closeScale;
        EaseOut(close,OpacityProperty,show ? 1 : 0,Motion.HoverDuration);
        EaseOut(closeScale,ScaleTransform.ScaleXProperty,show || Reduce ? 1 : Motion.CloseScale,Motion.HoverDuration);
        EaseOut(closeScale,ScaleTransform.ScaleYProperty,show || Reduce ? 1 : Motion.CloseScale,Motion.HoverDuration);
    }

    // What the close button does: dismiss an idle teammate, or put the lone mark away.
    void Minimize()
    {
        if (agents.Count > 1 && !worker.Busy && !review.IsVisible) StopSelected();
        else if (expanded) SetExpanded(false);
        else if (Actions.OnMinimize is { } minimize) minimize();
        UpdateClose();
    }

    // What the Mac app calls on the mark. The session can replace any of them.
    ControlActions? actions;
    public ControlActions Actions
    {
        get => actions ??= new(onDrag: MovePanel,onResetPosition: ResetPosition,onMinimize: Hide);
        set => actions = value;
    }
    PanelDock? dock;
    CGPoint? dragOrigin;
    Point? press;
    bool dragging;

    // The pointer in interface units on the whole desktop, which stays put while the window moves.
    Point Hand(MouseEventArgs e)
    {
        var point = PointToScreen(e.GetPosition(this));
        double scale = Scale();
        return new(point.X/scale,point.Y/scale);
    }

    void Drag(MouseEventArgs e,bool ended)
    {
        if (press is not Point start) return;
        var now = Hand(e);
        var moved = new CGSize(now.X-start.X,now.Y-start.Y);
        if (!dragging && !ended && e.LeftButton == MouseButtonState.Pressed &&
            Math.Sqrt(moved.Width*moved.Width+moved.Height*moved.Height) >= 6)
        {
            dragging = true;
            Hover(false);
        }
        if (dragging) Actions.OnDrag?.Invoke(moved,ended);
        if (!ended) return;
        // A drag is not a click on the mark.
        if (dragging) e.Handled = true;
        EndDrag();
    }

    void EndDrag()
    {
        bool was = dragging;
        dragging = false;
        press = null;
        dragOrigin = null;
        if (was && launcher.IsMouseCaptured) launcher.ReleaseMouseCapture();
        if (was) Hover(launcher.IsMouseOver);
    }

    // Moving a window never redraws it, so the mark follows the hand without a frame of delay.
    void MovePanel(CGSize translation,bool ended)
    {
        var origin = dragOrigin ?? new CGPoint(Left+Width/2,-Top);
        var result = PanelPlacement.Dragged(origin,translation,WorkArea(),CompactWidth,Math.Max(62,ActualHeight));
        dragOrigin = ended ? null : origin;
        dock = result.Dock;
        carried = PanelPlacement.Downward(result.Anchor);
        if (ended)
        {
            FrameClock.Remove(Carry);
            Carry(0);
            UpdatePointer();
            RememberPlace();
        }
        else FrameClock.Add(Carry);
    }

    CGPoint? carried;

    // The hand can report many moves between two frames. The window moves once per frame,
    // on both axes at the same time, and Windows reports the new place back to Left and Top.
    void Carry(double now)
    {
        if (carried is not CGPoint anchor) return;
        carried = null;
        double scale = Scale();
        if (handle == 0 || !BarNative.SetWindowPos(handle,0,(int)Math.Round((anchor.X-Width/2)*scale),(int)Math.Round(anchor.Y*scale),0,0,0x0001|0x0004|0x0010))
        {
            Left = anchor.X-Width/2;
            Top = anchor.Y;
        }
    }

    void ResetPosition()
    {
        dock = null;
        RememberPlace();
        primary.ArrangeAgents();
    }

    void Quit()
    {
        if (Actions.OnQuit is { } quit) { quit(); return; }
        if (primary.tray != null) primary.tray.Visible = false;
        Application.Current.Shutdown();
    }

    void FillMarkMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        void Add(string title,Action? action)
        {
            if (action == null) return;
            var item = new MenuItem { Header = title };
            item.Click += (_,_) => action();
            menu.Items.Add(item);
        }
        if (agents.Count > 1) Add("Stop All",primary.ResetSession);
        Add(mic != null ? "Stop Listening" : "Start Listening",Listen);
        if (expanded) Add("Fold Command Field",() => SetExpanded(false));
        Add("Minimize",Actions.OnMinimize);
        if (dock != null) Add("Reset Position",Actions.OnResetPosition);
        menu.Items.Add(new Separator());
        Add("Manage Models…",() => Configure());
        Add("Voice Settings…",ConfigureVoice);
        Add("Send Feedback…",Actions.OnSendFeedback);
        menu.Items.Add(new Separator());
        Add("Quit Airglide",Quit);
    }

    void UpdatePointer()
    {
        bool working = worker.Busy || mic != null;
        bool result = answer.IsVisible && answer.Words.Length != 0;
        bool visible = agents.Count>1 && !desktop.Guiding && !expanded &&
            (working || result || worker.Prompt.Length>0);
        bool arriving = pointer.Visibility != Visibility.Visible;
        pointer.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            double x = Width/2+24, y = 34.5;
            if (result && !worker.Busy)
            {
                x = Math.Min(Width-32,Width/2+answer.ActualWidth/2+3);
                y = answer.TranslatePoint(new Point(0,answer.ActualHeight*.55),root).Y;
            }
            if (arriving || rest != (x,y))
            {
                rest = (x,y);
                Glide(travel,TranslateTransform.XProperty,x,Motion.Panel,arriving ? Width/2 : null);
                Glide(travel,TranslateTransform.YProperty,y,Motion.Panel,arriving ? 30 : null);
            }
        }
        // A resting pointer circles while its own assistant works, each at its own phase.
        Circle(visible && working && Animate && IsVisible);
    }

    void Circle(bool circle)
    {
        if (circle == moving) return;
        moving = circle;
        if (moving) FrameClock.Add(Drift);
        else
        {
            FrameClock.Remove(Drift);
            drift.X = drift.Y = 0;
        }
    }

    void Drift(double seconds)
    {
        var offset = Motion.RestingCursorOffset(seconds,logo.Phase,true,false);
        drift.X = offset.X;
        drift.Y = offset.Y;
    }

    // The Mac choreography: the mark shrinks toward its top edge while the field drops in
    // below it. Only transforms and opacity move. Layout changes once, when the field takes or gives up its room.
    void SetExpanded(bool open)
    {
        if (expanded == open) return;
        expanded = open;
        AutomationProperties.SetName(launcher,open ? "Collapse Airglide composer" : "Open Airglide composer");
        composer.IsEnabled = open;
        Compose();
        bool arriving = open && composer.Visibility != Visibility.Visible;
        if (open)
        {
            composer.Visibility = Visibility.Visible;
            composer.UpdateLayout();
            draft.Focus();
        }
        else if (IsKeyboardFocusWithin) launcher.Focus();
        UpdatePointer();
        UpdateClose();
        // Reduced motion leaves the mark at full size and only fades the field.
        double mark = open && !Reduce ? Motion.ExpandedMarkScale : 1;
        double field = open || Reduce ? 1 : Motion.FieldScale;
        Settle(logoSlide,TranslateTransform.XProperty,0);
        var axes = new[]{ScaleTransform.ScaleXProperty,ScaleTransform.ScaleYProperty};
        if (!IsVisible)
        {
            foreach (var axis in axes)
            {
                Settle(logoScale,axis,mark);
                Settle(fieldScale,axis,1);
            }
            Settle(composer,OpacityProperty,open ? 1 : 0);
            composer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        foreach (var axis in axes)
        {
            Glide(logoScale,axis,mark,Motion.Panel);
            if (Reduce) Settle(fieldScale,axis,1);
            else Glide(fieldScale,axis,field,Motion.Smooth,arriving ? Motion.FieldScale : null);
        }
        Glide(composer,OpacityProperty,open ? 1 : 0,Motion.Smooth,arriving ? 0 : null,() =>
        {
            if (!expanded) composer.Visibility = Visibility.Collapsed;
        });
    }

    readonly ScaleTransform badgeScale = new();
    bool leaving;

    void LeaveStatus()
    {
        leaving = false;
        status.MinWidth = 0;
        Settle(status,OpacityProperty,1);
        status.Visibility = Visibility.Collapsed;
    }

    /// How the Mac app would present this assistant right now: the state of its mark and its status strip.
    StatusPresentation Presentation => StatusPresentation.Resolve(
        workerTitle: agents.Count > 1 ? worker.Prompt : "",
        workerProgress: "",
        workerRunning: worker.Busy,
        workerError: null,
        sessionStatus: notice.Length > 0 ? notice : worker.Status,
        selected: true,
        team: agents.Count > 1,
        folded: !expanded,
        pending: review.IsVisible ? new Step("click") : null,
        listening: mic != null,
        speaking: mic != null && voice.Playing,
        synthesizing: false,
        previewing: false,
        workerCancelled: worker.Status == "Stopped");

    void Refresh()
    {
        speak.Content = session.Output.Enabled ? "" : "";
        logo.Busy = mic != null || worker.Busy;
        logo.State = Presentation.State;
        launcher.ToolTip = worker.Prompt.Length == 0 ? "Airglide" : worker.Prompt;
        string state = notice.Length > 0 ? notice : worker.Status;
        if (state == "" && mic != null) state = voice.Playing ? "Speaking" : "Listening";
        if (agents.Count > 1 && worker.Prompt.Length > 0)
        {
            string prompt = worker.Prompt.Length > 32 ? worker.Prompt[..32]+"…" : worker.Prompt;
            state = state.Length == 0 ? prompt : state+"  ·  "+prompt;
        }
        bool shown = status.Visibility == Visibility.Visible && !leaving;
        bool changed = badge.Text != state;
        badge.Text = state;
        badge.MaxWidth = double.IsNaN(Width) ? 260 : Math.Max(80,Width-140);
        badge.TextWrapping = TextWrapping.Wrap;
        bool fresh = ShowHeard();
        // Beside a reply or a review the strip holds only the words that were heard.
        bool heard = heardLine.Visibility == Visibility.Visible;
        badge.Visibility = state.Length == 0 && heard ? Visibility.Collapsed : Visibility.Visible;
        stop.Content = logo.Busy ? "" : "";
        stop.ToolTip = logo.Busy ? "Stop this task" : this == primary ? "Dismiss reply" : "Close this Airglide";
        AutomationProperties.SetName(stop,(string)stop.ToolTip);
        var axes = new[]{ScaleTransform.ScaleXProperty,ScaleTransform.ScaleYProperty};
        if (state.Length == 0 && !heard)
        {
            if (shown && IsVisible && !Reduce)
            {
                // The strip keeps its size while it shrinks back toward the mark and fades.
                leaving = true;
                status.MinWidth = status.ActualWidth;
                foreach (var axis in axes) Glide(badgeScale,axis,Motion.BadgeScale,Motion.Panel);
                Glide(status,OpacityProperty,0,Motion.Panel,done:() => LeaveStatus());
            }
            else if (!leaving) LeaveStatus();
        }
        else
        {
            leaving = false;
            status.MinWidth = 0;
            status.Visibility = Visibility.Visible;
        }
        if ((state.Length != 0 || heard) && IsVisible)
        {
            if (!shown)
            {
                // The status strip grows out of its top edge under the mark.
                status.RenderTransformOrigin = new(.5,0);
                status.RenderTransform = badgeScale;
                if (!Reduce)
                {
                    Glide(badgeScale,ScaleTransform.ScaleXProperty,1,Motion.Panel,Motion.BadgeScale);
                    Glide(badgeScale,ScaleTransform.ScaleYProperty,1,Motion.Panel,Motion.BadgeScale);
                }
                Glide(status,OpacityProperty,1,Motion.Panel,0);
            }
            else if ((changed || fresh) && !leaving)
            {
                EaseOut(badge,OpacityProperty,1,Motion.CaptionFadeDuration,Motion.CaptionFadeDelay,0);
                // A new request's words fade in, even when they and its outcome read as the last ones did.
                if (fresh) Glide(heardLine,OpacityProperty,1,Motion.Panel,0);
            }
        }
        UpdatePointer();
        UpdateClose();
    }
}

file static class BarNative
{
    [System.Runtime.InteropServices.DllImport("user32")]
    public static extern bool SetWindowPos(nint window,nint after,int x,int y,int width,int height,uint flags);
}
