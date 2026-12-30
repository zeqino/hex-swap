using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HexSwap;

class WindowTests
{
    class Assets : IHeroAssets
    {
        public int Requests;
        public bool Bad;
        public byte[] Picture=File.ReadAllBytes("ui/icons/22.png");
        public TaskCompletionSource<HeroInfo[]> DelayedHeroes;
        public TaskCompletionSource<byte[]> Delayed;
        public Task<HeroInfo[]> Heroes()
        {
            if (Bad) throw new IOException();
            if (DelayedHeroes!=null) return DelayedHeroes.Task;
            return Task.FromResult(new[] {
                new HeroInfo { id=-1, name="无" },
                new HeroInfo { id=9999, name="测试称号", description="新英雄" },
                new HeroInfo { id=9998, name="新称号", description="补同步英雄" },
                new HeroInfo { id=81, name="探险家", description="更新名称" }
            });
        }
        public Task<byte[]> Icon(int id)
        {
            Requests++;
            if (Delayed!=null) return Delayed.Task;
            return Task.FromResult(Bad ? new byte[10] : Picture);
        }
    }

    static async Task TestUpdates(App app, UniformGrid grid)
    {
        var assets=new Assets();
        int[] ids={9999};
        app.engine.Bench=ids;
        app.engine.Changed();
        var button=(Button)grid.Children[0];
        var stack=(StackPanel)button.Content;
        var text=(TextBlock)stack.Children[1];
        var portrait=(Border)stack.Children[0];
        Check(text.Text=="#9999");
        await app.heroes.Sync(assets,true,81,ids);
        Check(grid.Children[0]==button && text.Text=="新英雄" && portrait.Background is ImageBrush);
        Check(button.ToolTip.ToString().Contains("测试称号"));
        Check(((TextBlock)app.window.FindName("Current")).Text=="更新名称");
        var first=app.heroes.ImageOf(9999);
        await app.heroes.Sync(assets,true,81,ids);
        Check(assets.Requests==2);
        Console.WriteLine("PASS new champion, changed name, in-place rendering and deduplication");

        await app.heroes.Sync(assets,false,0,new int[0]);
        assets.Picture=File.ReadAllBytes("ui/icons/99.png");
        await app.heroes.Sync(assets,true,81,ids);
        var next=app.heroes.ImageOf(9999);
        Check(first!=next && ((ImageBrush)portrait.Background).ImageSource==next);
        var path=Path.Combine(Path.GetFullPath("output"),"heroes-"+Guid.NewGuid().ToString("N"));
        var cached=new HeroCatalog(path);
        await cached.Sync(assets,true,81,ids);
        Check(File.ReadAllBytes(Path.Combine(path,"9999.png")).SequenceEqual(assets.Picture));
        assets.Picture=File.ReadAllBytes("ui/icons/103.png");
        await cached.Sync(new Assets{Picture=assets.Picture},true,81,ids);
        Check(File.ReadAllBytes(Path.Combine(path,"9999.png")).SequenceEqual(assets.Picture));
        var restored=new HeroCatalog(path);
        Check(restored.ImageOf(9999)!=null && restored.Name(9999)=="新英雄");
        Console.WriteLine("PASS changed portraits with identical IDs, reconnect and persisted cache");

        var saved=restored.ImageOf(9999);
        await restored.Sync(new Assets{Bad=true},true,81,ids);
        Check(restored.ImageOf(9999)==saved && restored.Name(9999)=="新英雄");
        File.WriteAllText(Path.Combine(path,"heroes.json"),"{");
        File.WriteAllText(Path.Combine(path,"81.png"),"bad");
        var fallback=new HeroCatalog(path);
        Check(fallback.Name(81)=="伊泽瑞尔" && fallback.ImageOf(81)!=null);
        var aliasCatalog = new HeroCatalog(null);
        Check(aliasCatalog.Search("火女").First().Id == 1 &&
            aliasCatalog.Search("heianzhinv").First().Id == 1 &&
            aliasCatalog.Search("ANNIE").First().Id == 1 &&
            aliasCatalog.Search("ID 81").First().Id == 81 &&
            aliasCatalog.Search("#81").First().Id == 81);
        var slow=new Assets{Delayed=new TaskCompletionSource<byte[]>()};
        var loading=restored.Sync(slow,true,9999,new int[0]);
        await restored.Sync(null,false,0,new int[0]);
        slow.Delayed.SetResult(assets.Picture);
        await loading;
        Check(restored.ImageOf(9999)==saved);
        Console.WriteLine("PASS broken PNG and JSON, failed requests, discarded stale response");
        foreach (string file in new[]{"81.png","9999.png","heroes.json"}) File.Delete(Path.Combine(path,file));
        Directory.Delete(path);

        // M-2: Sync while busy must queue resync for transition into ChampSelect and new bench heroes
        var lobbyGate = new TaskCompletionSource<HeroInfo[]>();
        var resyncAssets = new Assets { DelayedHeroes = lobbyGate };
        var catalog = new HeroCatalog(null);
        var firstSync = catalog.Sync(resyncAssets, false, 0, new int[0]);
        // Transition to ChampSelect while lobby summary request is still in-flight
        await catalog.Sync(resyncAssets, true, 81, new[] { 9999 });
        resyncAssets.DelayedHeroes = null;
        lobbyGate.SetResult(new[] { new HeroInfo { id=9999, name="旧", description="旧名称" } });
        await firstSync;
        Check(catalog.Name(9999) == "新英雄" && catalog.ImageOf(9999) != null);

        // New bench hero arrives while icon download is busy -> automatically fetched on follow-up pass
        var iconGate = new TaskCompletionSource<byte[]>();
        var benchAssets = new Assets { Delayed = iconGate };
        var iconSync = catalog.Sync(benchAssets, true, 81, new[] { 9999 });
        await catalog.Sync(benchAssets, true, 81, new[] { 9999, 9998 });
        benchAssets.Delayed = null;
        iconGate.SetResult(benchAssets.Picture);
        await iconSync;
        Check(catalog.ImageOf(9998) != null);
        Console.WriteLine("PASS HeroCatalog.Sync queues resync when busy (lobby->ChampSelect and new bench hero)");
    }

    static void TestSingleInstanceMutex()
    {
        string name = @"Local\HexSwap.Test." + Guid.NewGuid().ToString("N");
        using (var first = App.TryAcquireInstance(name))
        {
            Check(first != null);
            Check(App.TryAcquireInstance(name) == null);
        }
        // Denied DACL simulates an elevated instance whose mutex denies normal-user access
        string deniedName = @"Local\HexSwap.Denied." + Guid.NewGuid().ToString("N");
        bool created;
        var emptySecurity = new MutexSecurity();
        using (var restricted = new Mutex(true, deniedName, out created, emptySecurity))
        {
            Check(created);
            Check(App.TryAcquireInstance(deniedName) == null);
        }
        Console.WriteLine("PASS single-instance mutex handles duplicate launch and UnauthorizedAccessException");
    }

    static void TestDelayInputSanitization(App app)
    {
        bool wasOpen = app.IsDelayPopoverOpen;
        app.SetDelayPopoverOpen(true);
        var box = (TextBox)app.window.FindName("DelayMin");
        string before = box.Text;
        try
        {
            var fullWidth = new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, box, "１２３"))
                { RoutedEvent = UIElement.PreviewTextInputEvent };
            box.RaiseEvent(fullWidth);
            Check(fullWidth.Handled);

            var ascii = new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                new TextComposition(InputManager.Current, box, "250"))
                { RoutedEvent = UIElement.PreviewTextInputEvent };
            box.RaiseEvent(ascii);
            Check(!ascii.Handled);

            // Pasting whitespace-padded ASCII digits normalizes cleanly; full-width digits are rejected
            box.Text = "";
            box.SelectAll();
            var pasteOk = new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, "  345  "), false, DataFormats.UnicodeText);
            box.RaiseEvent(pasteOk);
            Check(box.Text == "345");

            var pasteFullWidth = new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, "１２３"), false, DataFormats.UnicodeText);
            box.RaiseEvent(pasteFullWidth);
            Check(box.Text == "345");

            box.Text = before;
            Console.WriteLine("PASS delay input enforces ASCII digits and trims pasted values");
        }
        finally
        {
            box.Text = before;
            if (!wasOpen) app.SetDelayPopoverOpen(false, false);
        }
    }

    static void Capture(Window w, string name, int scale=1)
    {
        w.UpdateLayout();
        var panel = (FrameworkElement)w.Content;
        CaptureElement(panel, name, scale);
    }
    static void CaptureElement(FrameworkElement panel, string name, int scale=1)
    {
        var image = new RenderTargetBitmap((int)Math.Ceiling(panel.ActualWidth*scale),(int)Math.Ceiling(panel.ActualHeight*scale),96*scale,96*scale,PixelFormats.Pbgra32);
        image.Render(panel);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (var f=File.Create("output/" + name + ".png")) encoder.Save(f);
        Console.WriteLine("Captured " + name);
    }
    static void Check(bool ok, [System.Runtime.CompilerServices.CallerLineNumber] int line=0)
    {
        if (!ok) throw new Exception("Window check failed at line "+line);
    }
    static void MoveFocus(TextBox from, IInputElement to)
    {
        from.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice,0,from,to)
            { RoutedEvent=Keyboard.LostKeyboardFocusEvent });
    }
    static void CheckHit(Window window, FrameworkElement control)
    {
        window.UpdateLayout();
        var point = control.TranslatePoint(new Point(control.ActualWidth/2, control.ActualHeight/2), window);
        var hit = window.InputHitTest(point) as DependencyObject;
        if (!control.IsEnabled || hit == null || (control != hit && !control.IsAncestorOf(hit)))
            throw new Exception("Unreachable control: " + control.Name);
    }
    static void CheckInsideWindow(Window window, FrameworkElement control, string label)
    {
        window.UpdateLayout();
        var topLeft = control.TranslatePoint(new Point(0, 0), window);
        var bottomRight = control.TranslatePoint(new Point(control.ActualWidth, control.ActualHeight), window);
        if (control.ActualWidth <= 0 || control.ActualHeight <= 0 ||
            topLeft.X < 0 || topLeft.Y < 0 ||
            bottomRight.X > window.ActualWidth + 0.5 || bottomRight.Y > window.ActualHeight + 0.5)
        {
            throw new Exception(string.Format(
                "Control clipped outside window [{0}]: ({1:0.#},{2:0.#})-({3:0.#},{4:0.#}) in {5:0.#}x{6:0.#}",
                label, topLeft.X, topLeft.Y, bottomRight.X, bottomRight.Y, window.ActualWidth, window.ActualHeight));
        }
    }
    static void VerifyDelayPopoverBounds(Window w, string modeLabel)
    {
        var popover = (Border)w.FindName("DelayPopover");
        var toggle = (CheckBox)w.FindName("DelaySwap");
        var range = (StackPanel)w.FindName("DelayRange");
        var minBox = (TextBox)w.FindName("DelayMin");
        var maxBox = (TextBox)w.FindName("DelayMax");
        var p0 = (Button)w.FindName("DelayPreset0");
        var pFast = (Button)w.FindName("DelayPresetFast");
        var pDef = (Button)w.FindName("DelayPresetDefault");
        var hint = (TextBlock)w.FindName("DelayPopoverHint");

        CheckInsideWindow(w, popover, modeLabel + ":DelayPopover");
        CheckInsideWindow(w, toggle, modeLabel + ":DelaySwap");
        CheckInsideWindow(w, range, modeLabel + ":DelayRange");
        CheckInsideWindow(w, minBox, modeLabel + ":DelayMin");
        CheckInsideWindow(w, maxBox, modeLabel + ":DelayMax");
        CheckInsideWindow(w, p0, modeLabel + ":DelayPreset0");
        CheckInsideWindow(w, pFast, modeLabel + ":DelayPresetFast");
        CheckInsideWindow(w, pDef, modeLabel + ":DelayPresetDefault");
        CheckInsideWindow(w, hint, modeLabel + ":DelayPopoverHint");

        Check(p0.ActualHeight >= 24 && pFast.ActualHeight >= 24 && pDef.ActualHeight >= 24);
        CheckHit(w, toggle);
        CheckHit(w, p0);
        CheckHit(w, pFast);
        CheckHit(w, pDef);
        if (toggle.IsChecked == true)
        {
            Check(minBox.ActualHeight == 24 && maxBox.ActualHeight == 24);
            CheckHit(w, minBox);
            CheckHit(w, maxBox);
        }
    }
    static void VerifyMoreMenuBounds(Window w, string modeLabel)
    {
        var menu = (Border)w.FindName("MoreMenu");
        var accept = (CheckBox)w.FindName("AutoAccept");
        var ret = (CheckBox)w.FindName("AutoReturn");
        var autoExit = (CheckBox)w.FindName("AutoExit");
        var checkUpdates = (CheckBox)w.FindName("CheckUpdates");
        var checkBtn = (Button)w.FindName("CheckUpdateBtn");
        var helpBtn = (Button)w.FindName("Help");
        var footer = (FrameworkElement)w.FindName("MenuFooterRow");
        var scroll = (ScrollViewer)w.FindName("MoreMenuScroll");
        CheckInsideWindow(w, menu, modeLabel + ":MoreMenu");
        CheckInsideWindow(w, accept, modeLabel + ":AutoAccept");
        CheckInsideWindow(w, ret, modeLabel + ":AutoReturn");
        CheckInsideWindow(w, autoExit, modeLabel + ":AutoExit");
        CheckInsideWindow(w, checkUpdates, modeLabel + ":CheckUpdates");
        CheckInsideWindow(w, checkBtn, modeLabel + ":CheckUpdateBtn");
        CheckInsideWindow(w, helpBtn, modeLabel + ":Help");
        CheckInsideWindow(w, footer, modeLabel + ":MenuFooterRow");
        Check(scroll.ScrollableHeight == 0);
        CheckHit(w, accept);
        CheckHit(w, ret);
        CheckHit(w, autoExit);
        CheckHit(w, checkUpdates);
        CheckHit(w, checkBtn);
        CheckHit(w, helpBtn);
    }
    static void UpdateBench(App app, params int[] ids)
    {
        app.engine.HandleEvent(new ClientEvent {
            Kind=EventKind.Select,
            Select=new Selection {
                localPlayerCellId=2, benchEnabled=true,
                myTeam=new[] { new Champion { cellId=2, championId=app.engine.Current } },
                benchChampions=ids.Select(id => new Champion { championId=id }).ToArray()
            }
        });
    }
    static async Task TestCompactWindow(App app, UniformGrid grid)
    {
        var w=app.window;
        var history=(ScrollViewer)w.FindName("History");
        history.ScrollToBottom();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        double previous=history.VerticalOffset;
        Check(previous>0);
        app.engine.Log("新消息",false);
        app.engine.Log("第二条新消息",false);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(history.VerticalOffset==previous+52);
        history.ScrollToTop();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        app.engine.Log("已回到最新记录",false);
        Check(history.VerticalOffset==0);
        Console.WriteLine("PASS history stays anchored while reviewing older entries");
        UpdateBench(app,888,222,99,157,22,64,51,202,412,55);
        app.FitWorkArea(new Size(390,378));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var delayBtn = (Button)w.FindName("DelayBtn");
        var wishBtn = (Button)w.FindName("WishlistBtn");
        var input=(TextBox)w.FindName("DelayMax");
        Check(w.ActualWidth==390 && w.ActualHeight==378 && delayBtn.ActualHeight>=24);
        Check(((FrameworkElement)w.Content).LayoutTransform.Value.IsIdentity);
        CheckInsideWindow(w, delayBtn, "compact-390x378:DelayBtn");
        CheckHit(w, delayBtn);
        CheckHit(w, wishBtn);
        var wishRight = wishBtn.TranslatePoint(new Point(wishBtn.ActualWidth, 0), w).X;
        var delayLeft = delayBtn.TranslatePoint(new Point(0, 0), w).X;
        Check(wishRight + 8 <= delayLeft);
        CheckHit(w,(Button)w.FindName("MoreBtn"));
        var autoStatus = (Button)w.FindName("AutoStatusBtn");
        if (autoStatus.Visibility == Visibility.Visible)
        {
            Check(autoStatus.ActualHeight >= 24);
            CheckHit(w, autoStatus);
        }
        app.SetDelayPopoverOpen(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        VerifyDelayPopoverBounds(w, "compact-390x378");
        Check(input.ActualHeight == 24);
        app.SetDelayPopoverOpen(false);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        app.SetMoreMenuOpen(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        VerifyMoreMenuBounds(w, "compact-390x378");
        app.SetMoreMenuOpen(false);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        CheckHit(w,(Button)grid.Children[4]);
        Check(AutomationProperties.GetName((Button)grid.Children[0]).Contains("戈拉斯克"));
        Capture(w,"compact");
        Capture(w,"compact-2x",2);
        var scroll=(ScrollViewer)w.FindName("BenchScroll");
        var bar=(ScrollBar)scroll.Template.FindName("PART_VerticalScrollBar",scroll);
        Check(bar.IsVisible && bar.Track!=null && bar.Track.Thumb.ActualHeight>0);
        ScrollBar.PageDownCommand.Execute(null,bar);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        CheckHit(w,(Button)grid.Children[9]);
        app.FitWorkArea(new Size(350,396));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(w.ActualWidth<=350 && w.ActualHeight<=396);
        CheckHit(w, delayBtn);
        Capture(w,"narrow");
        app.FitWorkArea(new Size(1024,768));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(w.ActualWidth==466 && w.ActualHeight==528 && scroll.ScrollableHeight==0);
        app.SetDelayPopoverOpen(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        VerifyDelayPopoverBounds(w, "regular-466x528");
        Check(scroll.ScrollableHeight == 0);
        app.SetDelayPopoverOpen(false);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        app.SetMoreMenuOpen(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        VerifyMoreMenuBounds(w, "regular-466x528");
        app.SetMoreMenuOpen(false);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Console.WriteLine("PASS compact mode keeps full-size delay capsule/popover, unclipped settings popover and both bench rows accessible");
    }

    static async Task TestSwapWait(App app, UniformGrid grid, long sent)
    {
        var engine=app.engine;
        var w=app.window;
        var tip=(TextBlock)w.FindName("Tip");
        long now=sent+200;
        engine.NowMs=()=>now;
        engine.DelayAsync=(ms,ct)=>Task.Delay(System.Threading.Timeout.Infinite,ct);
        UpdateBench(app,103,222,99,157,22,64,51,202,412,55);
        var ready=(Button)grid.Children[1];
        var cooling=(Button)grid.Children[9];
        Check(!ready.IsEnabled && AutomationProperties.GetName(ready).Contains("暂不能换"));
        Check(tip.Text.Contains("0.8 秒") && !tip.Text.Contains("立即换"));
        CheckHit(w,cooling);
        Check(AutomationProperties.GetName(cooling).Contains("预约换为"));
        Capture(w,"swap-throttle");
        var delay=(CheckBox)w.FindName("DelaySwap");
        delay.IsChecked=false;
        Check(!cooling.IsEnabled && !ready.IsEnabled && !tip.Text.Contains("预约"));
        delay.IsChecked=true;
        var reserved=engine.Swap(55);
        Check(cooling.IsEnabled && engine.Reserved==55 && engine.ReservedDelayMs==180);
        Check(!await engine.Swap(222) && engine.Reserved==55 && !reserved.IsCompleted);
        Check(!await engine.Swap(55) && !await reserved && !engine.ReservedDelayMs.HasValue);
        now=sent+999;
        app.UpdateTimers(true);
        Check(!ready.IsEnabled && tip.Text.Contains("0.1 秒"));
        now=sent+1000;
        app.UpdateTimers(true);
        CheckHit(w,ready);
        Check(AutomationProperties.GetName(ready).Contains("立即换为") && tip.Text.Contains("已就绪立即换"));
        Console.WriteLine("PASS swap wait at 200/999/1000 ms, immediate mode, reserve and cancel during wait");
    }

    static async Task TestMissTiming(App app)
    {
        var w=app.window;
        var engine=app.engine;
        var grid=(UniformGrid)w.FindName("Bench");
        var logs=(StackPanel)w.FindName("Logs");
        long now=Math.Max(50000, engine.NowMs()+5000);
        engine.NowMs=()=>now;
        engine.DelayAsync=(ms,ct)=>Task.Delay(System.Threading.Timeout.Infinite,ct);
        UpdateBench(app,103,222,99,157,22,64,51,202,412);
        UpdateBench(app,103,222,99,157,22,64,51,202,412,55);
        now+=2800;
        var button=(Button)grid.Children[9];
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Check(engine.Reserved==55);
        await Task.Delay(242);
        now+=242;
        UpdateBench(app,103,222,99,157,22,64,51,202,412);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var last=(Grid)logs.Children[0];
        var stamp=(TextBlock)last.Children[0];
        var result=(TextBlock)last.Children[1];
        Check(engine.Reserved==0 && !result.Text.Contains("242ms") && result.Text.Contains("冷却后 42ms"));
        Check(result.Text.Contains("卡特琳娜") && result.ToolTip.ToString()==result.Text);
        Check(stamp.Text.Length==12 && stamp.Text[8]=='.' && stamp.ActualWidth < result.Margin.Left);
        Capture(w,"missed-reservation");
        app.FitWorkArea(new Size(390,378));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(stamp.ActualWidth < result.Margin.Left && result.ActualWidth>=200);
        Capture(w,"missed-compact");
        UpdateBench(app,103,222,99,157,22,64,51,202,412,888);
        var pending=engine.Swap(888);
        now+=3169;
        UpdateBench(app,103,222,99,157,22,64,51,202,412);
        Check(!await pending);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        result=(TextBlock)((Grid)logs.Children[0]).Children[1];
        Check(result.Text.StartsWith("未抢到（未发送）· 冷却后 169ms") && result.Text.Contains("戈拉斯克"));
        Check(result.Focusable && ToolTipService.GetShowsToolTipOnKeyboardFocus(result)==true);
        Check(new TextBlockAutomationPeer(result).GetName()==result.Text && result.ToolTip.ToString()==result.Text);
        Capture(w,"long-miss");
        engine.Log("请求失败 · HTTP 409 · 实际延迟 1000ms · "+app.heroes.Name(888),true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        result=(TextBlock)((Grid)logs.Children[0]).Children[1];
        var required=new TextBlock {Text="请求失败 · HTTP 409 · 实际延迟 1000ms · …",FontSize=result.FontSize,FontFamily=result.FontFamily};
        required.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
        Check(required.DesiredSize.Width<=result.ActualWidth);
        Capture(w,"long-failure");
        app.FitWorkArea(new Size(1024,768));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Console.WriteLine("PASS compact history prioritizes send status, HTTP code and delay with keyboard access to full text");
    }

    static async Task TestReservationEdit(App app)
    {
        var w=app.window;
        var engine=app.engine;
        var tip=(TextBlock)w.FindName("Tip");
        var logs=(StackPanel)w.FindName("Logs");
        var min=(TextBox)w.FindName("DelayMin");
        var max=(TextBox)w.FindName("DelayMax");
        var toggle=(CheckBox)w.FindName("DelaySwap");
        var bench=(UniformGrid)w.FindName("Bench");
        var nextRandom=engine.NextRandom;
        engine.NextRandom=(lo,hi)=>hi;
        min.Text="120";
        max.Text="200";
        MoveFocus(max,toggle);
        var initial=await new Demo { Heroes=new[] { engine.Current,888,222,99,157,22,64,51,202,412 } }.Select();
        initial.timer.phase="BAN_PICK";
        engine.HandleEvent(new ClientEvent { Kind=EventKind.Select, Deleted=true });
        engine.HandleEvent(new ClientEvent { Kind=EventKind.Select, Select=initial });
        var swap=engine.Swap(888);
        min.Text="70";
        max.Text="180";
        MoveFocus(max,toggle);
        Check(tip.Text.Contains("本次 +200ms") && ((TextBlock)((Grid)logs.Children[0]).Children[1]).Text.Contains("下次预约生效"));
        app.FitWorkArea(new Size(390,378));
        ((ScrollViewer)w.FindName("BenchScroll")).ScrollToTop();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Capture(w,"delay-edited");
        CheckHit(w,(Button)bench.Children[0]);
        var replacement=engine.Swap(222);
        Check(!await swap && tip.Text.Contains("本次 +180ms") && engine.ReservedDelayMs==180);
        engine.CancelReservation();
        Check(!await replacement && !engine.ReservedDelayMs.HasValue);
        min.Text="180";
        MoveFocus(min,toggle);
        engine.NextRandom=nextRandom;
        app.FitWorkArea(new Size(1024,768));
        Console.WriteLine("PASS current reservation keeps its delay, new settings apply to the next reservation");
    }

    static async Task TestLaunchButton(App app)
    {
        var w=app.window;
        var engine=app.engine;
        var button=(Button)w.FindName("Launch");
        var reason=(TextBlock)w.FindName("Reason");
        var logs=(StackPanel)w.FindName("Logs");
        var hint=(TextBlock)w.FindName("Hint");
        var history=(ScrollViewer)w.FindName("History");
        Action click=()=>button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Action<int> state=error=>{engine.Error=error;engine.Changed();};
        state(-1);
        Check(!button.IsVisible && app.LaunchGame==null);
        int calls=0;
        var gate=new TaskCompletionSource<LaunchResult>();
        app.LaunchGame=()=>{calls++;return gate.Task;};
        long now=100;
        engine.NowMs=()=>now;
        foreach(int error in new[]{-5,-2,-3,-4,-6,0})
        {
            state(error);
            click();
            Check(!button.IsVisible && calls==0);
        }
        state(-1);
        CheckHit(w,button);
        app.FitWorkArea(new Size(390,378));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        CheckHit(w,button);
        Capture(w,"launch-compact");
        app.FitWorkArea(new Size(1024,768));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        click();
        click();
        Check(calls==1 && !button.IsVisible && reason.Text.Contains("正在启动"));
        gate.SetResult(LaunchResult.Requested);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        state(-1);
        click();
        Check(calls==1 && !button.IsVisible);
        now+=90000;
        state(-1);
        CheckHit(w,button);
        Check(((TextBlock)((Grid)logs.Children[0]).Children[1]).Text.Contains("尚未检测到游戏"));
        Check(reason.Text.Contains("尚未检测到游戏") && hint.Text.Contains("更新"));
        Check(AutomationProperties.GetLiveSetting(reason)==AutomationLiveSetting.Polite);
        Capture(w,"launch-timeout");
        app.FitWorkArea(new Size(390,378));
        history.ScrollToBottom();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        foreach(var failure in new[]{LaunchResult.NotInstalled,LaunchResult.Failed,LaunchResult.Cancelled})
        {
            app.LaunchGame=()=>Task.FromResult(failure);
            click();
            state(-1);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            CheckHit(w,button);
            Check(history.VerticalOffset>0);
            if (failure==LaunchResult.NotInstalled)
            {
                Check(reason.Text.Contains("未找到 WeGame") && hint.Text.Contains("修复安装"));
                Capture(w,"launch-failure-compact");
            }
            else if (failure==LaunchResult.Failed) Check(reason.Text.Contains("失败") && hint.Text.Contains("重试"));
            else Check(reason.Text=="等待英雄联盟启动");
        }
        app.FitWorkArea(new Size(1024,768));
        app.LaunchGame=()=>Task.FromResult(LaunchResult.AlreadyRunning);
        click();
        Check(!button.IsVisible && reason.Text.Contains("正在启动"));
        state(0);
        Check(!button.IsVisible && !reason.Text.Contains("正在启动"));
        state(-1);
        CheckHit(w,button);
        Check(reason.Text=="等待英雄联盟启动");
        Console.WriteLine("PASS launch visibility, pending request, debounce, timeout, recovery and reconnect");
    }

    sealed class Preview : Demo
    {
        public bool Disconnected;
        public bool RejectReturn;
        public TaskCompletionSource<bool> LobbyCheck;
        public override Task<Flow> GameFlow()
        {
            if (Disconnected) throw new ClientError(-6);
            return base.GameFlow();
        }
        public override Task<bool> CanCreateLobby()
        {
            return LobbyCheck == null ? base.CanCreateLobby() : LobbyCheck.Task;
        }
        public override Task PlayAgain()
        {
            if (RejectReturn) throw new ClientError(409);
            return base.PlayAgain();
        }
    }

    static async Task TestMatchStatus(App app, Preview demo)
    {
        var w=app.window;
        var engine=app.engine;
        var reason=(TextBlock)w.FindName("Reason");
        var accept=(CheckBox)w.FindName("AutoAccept");
        var autoReturn=(CheckBox)w.FindName("AutoReturn");
        Action<string> flow = phase => {
            demo.Session.phase=phase;
            engine.HandleEvent(new ClientEvent { Kind=EventKind.Flow, Flow=demo.Session });
        };
        var create=(Button)w.FindName("CreateLobby");
        flow("None");
        Check(demo.Session.phase=="None" && new ButtonAutomationPeer(create).GetName()=="创建海克斯房");
        Check(create.ActualHeight == 34 && create.Cursor == Cursors.Hand);
        CheckHit(w,create);
        Capture(w,"create-lobby");
        app.FitWorkArea(new Size(390,378));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(create.ActualHeight == 30 && create.Cursor == Cursors.Hand);
        CheckHit(w,create);
        demo.LobbyCheck=new TaskCompletionSource<bool>();
        ((IInvokeProvider)new ButtonAutomationPeer(create)).Invoke();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(!create.IsEnabled && create.Content.ToString() == "创建中…" &&
            create.Cursor == Cursors.Arrow && reason.Text.Contains("正在创建") && demo.Session.phase=="None");
        demo.LobbyCheck.SetResult(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(demo.Session.phase=="Lobby" && demo.Session.QueueId()==2400);
        await engine.Poll();
        Check(!create.IsEnabled && create.Content.ToString() == "创建海克斯房" &&
            create.Cursor == Cursors.Arrow && reason.Text=="已在房间" && ((TextBlock)w.FindName("Phase")).Text=="海克斯大乱斗");
        app.FitWorkArea(new Size(1024,768));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Capture(w,"created-lobby");
        flow("None");
        Check(create.IsEnabled && demo.Session.phase=="None");
        Console.WriteLine("PASS manual lobby button, pending request, compact layout and leaving");
        accept.IsChecked=false;
        flow("ReadyCheck");
        Check(reason.Text.Contains("请在客户端"));
        var acceptGate=new TaskCompletionSource<bool>();
        engine.DelayAsync=(ms,ct)=>acceptGate.Task;
        accept.IsChecked=true;
        Check(engine.Accepting && reason.Text.Contains("正在自动确认"));
        Capture(w,"accepting");
        acceptGate.SetResult(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(engine.Accepted && reason.Text.Contains("已自动接受"));
        Console.WriteLine("PASS enabling during ReadyCheck starts acceptance without another event");
        flow("InProgress");
        autoReturn.IsChecked=true;
        flow("WaitingForStats");
        Check(reason.Text=="等待战绩结算");
        long now=100;
        engine.NowMs=()=>now;
        var returnGate=new TaskCompletionSource<bool>();
        engine.DelayAsync=(ms,ct)=>returnGate.Task;
        var cancelReturnBtn = (Button)w.FindName("CancelReturn");
        flow("PreEndOfGame");
        Check(reason.Text.Contains("3 秒") && cancelReturnBtn.Visibility == Visibility.Visible);
        CheckHit(w, cancelReturnBtn);
        now+=1000;
        app.UpdateTimers(true);
        Check(reason.Text.Contains("2 秒"));
        flow("EndOfGame");
        Check(reason.Text.Contains("2 秒") && cancelReturnBtn.Visibility == Visibility.Visible);
        Capture(w,"returning");
        ((IInvokeProvider)new ButtonAutomationPeer(cancelReturnBtn)).Invoke();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        returnGate.SetResult(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(!app.options.AutoReturn && autoReturn.IsChecked == false &&
            cancelReturnBtn.Visibility == Visibility.Collapsed &&
            reason.Text=="战绩结算" && demo.Session.phase=="EndOfGame");
        engine.DelayAsync=(ms,ct)=>Task.FromResult(0);
        autoReturn.IsChecked=true;
        Check(reason.Text=="已请求返回房间" && demo.Session.phase=="Lobby");
        await engine.Poll();
        Check(engine.ReturnState==ReturnStatus.Idle && ((TextBlock)w.FindName("Current")).Text=="游戏大厅");
        Check(reason.Text=="已在房间");
        demo.RejectReturn=true;
        flow("InProgress");
        flow("PreEndOfGame");
        Check(reason.Text.Contains("等待战绩页") && ((TextBlock)w.FindName("Hint")).Text.Contains("取消重试") &&
            cancelReturnBtn.Visibility == Visibility.Visible);
        flow("EndOfGame");
        Check(reason.Text=="自动返回房间失败" && ((TextBlock)w.FindName("Hint")).Text.Contains("手动返回") &&
            cancelReturnBtn.Visibility == Visibility.Collapsed);
        Capture(w,"return-failed");
        Console.WriteLine("PASS countdown, cancellation, return request, lobby and recovery states");
    }
    static async Task TestWindowPositionMemory()
    {
        var tempSettings = Path.Combine(Path.GetFullPath("output"), "pos-settings-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            // 1. Fresh launch with no saved position defaults to CenterScreen
            var fresh = new App(true, new Demo(), tempSettings);
            try
            {
                Check(!fresh.options.HasWindowPosition());
                Check(fresh.window.WindowStartupLocation == WindowStartupLocation.CenterScreen);
                Check(fresh.options.Pinned && fresh.window.Topmost);
            }
            finally { fresh.window.Close(); }

            // 2. Drag/move persists physical coordinates and restart restores them directly
            var app1 = new App(true, new Demo(), tempSettings);
            var w1 = app1.window;
            MonitorBounds[] monitors;
            int targetX, targetY;
            try
            {
                w1.ShowActivated = false;
                w1.ShowInTaskbar = false;
                var loaded1 = new TaskCompletionSource<bool>();
                w1.Loaded += delegate { loaded1.TrySetResult(true); };
                w1.Show();
                await loaded1.Task;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                monitors = app1.GetMonitors();
                Check(monitors.Length > 0);
                var primary = monitors[0];
                targetX = primary.WorkArea.Left + Math.Min(80, Math.Max(0, primary.WorkArea.Width - 500));
                targetY = primary.WorkArea.Top + Math.Min(60, Math.Max(0, primary.WorkArea.Height - 560));
                int physW, physH;
                WindowPlacement.ComputePhysicalSize(primary, out physW, out physH);
                app1.ApplyWindowPixelRect(new PixelRect(targetX, targetY, targetX + physW, targetY + physH));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(app1.RecordWindowPosition(true));
                var saved = Options.Read(tempSettings);
                Check(saved.HasWindowPosition() && saved.WindowX == targetX && saved.WindowY == targetY);
            }
            finally { w1.Close(); }

            // Restart reads saved coordinates and restores exact position (no CenterScreen)
            var app2 = new App(true, new Demo(), tempSettings);
            var w2 = app2.window;
            try
            {
                Check(w2.WindowStartupLocation == WindowStartupLocation.Manual);
                w2.ShowActivated = false;
                w2.ShowInTaskbar = false;
                var loaded2 = new TaskCompletionSource<bool>();
                w2.Loaded += delegate { loaded2.TrySetResult(true); };
                w2.Show();
                await loaded2.Task;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var restoredRect = app2.GetWindowPixelRect();
                Check(restoredRect.HasValue && restoredRect.Value.Left == targetX && restoredRect.Value.Top == targetY);

                // 3. Minimizing or receiving -32000 coordinates never overwrites valid saved position
                w2.WindowState = WindowState.Minimized;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(!app2.RecordWindowPosition(true));
            }
            finally { w2.Close(); }
            var afterMin = Options.Read(tempSettings);
            Check(afterMin.HasWindowPosition() && afterMin.WindowX == targetX && afterMin.WindowY == targetY);

            // Verify -32000 sentinel is rejected even if WindowState appears Normal
            var sentinelApp = new App(true, new Demo(), tempSettings);
            try
            {
                sentinelApp.GetWindowPixelRect = () => new PixelRect(-32000, -32000, -31534, -31472);
                Check(!sentinelApp.RecordWindowPosition(true));
                Check(sentinelApp.options.WindowX == targetX && sentinelApp.options.WindowY == targetY);
            }
            finally { sentinelApp.window.Close(); }

            // 4. Out-of-bounds saved position automatically clamps into visible monitor work area
            new Options { Pinned = true, WindowX = 99999, WindowY = 99999 }.Save(tempSettings);
            var app3 = new App(true, new Demo(), tempSettings);
            var w3 = app3.window;
            try
            {
                Check(w3.WindowStartupLocation == WindowStartupLocation.Manual);
                w3.ShowActivated = false;
                w3.ShowInTaskbar = false;
                var loaded3 = new TaskCompletionSource<bool>();
                w3.Loaded += delegate { loaded3.TrySetResult(true); };
                w3.Show();
                await loaded3.Task;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var clampedRect = app3.GetWindowPixelRect();
                Check(clampedRect.HasValue);
                bool insideAnyMonitor = monitors.Any(m =>
                    clampedRect.Value.Left >= m.WorkArea.Left &&
                    clampedRect.Value.Top >= m.WorkArea.Top &&
                    clampedRect.Value.Right <= m.WorkArea.Right &&
                    clampedRect.Value.Bottom <= m.WorkArea.Bottom);
                Check(insideAnyMonitor);
            }
            finally { w3.Close(); }

            // 5. Mixed-DPI multi-monitor restore and unplugged-monitor clamping via virtual monitors
            var dpiApp = new App(true, new Demo());
            try
            {
                var left150 = new MonitorBounds(new PixelRect(-2560, 0, 0, 1380), 144, 144);
                var main100 = new MonitorBounds(new PixelRect(0, 0, 1920, 1040), 96, 96);
                var right200 = new MonitorBounds(new PixelRect(1920, 0, 5760, 2080), 192, 192);
                PixelRect lastApplied = default(PixelRect);
                dpiApp.GetMonitors = () => new[] { left150, main100, right200 };
                dpiApp.ApplyWindowPixelRect = r => lastApplied = r;
                dpiApp.options.WindowX = 2400;
                dpiApp.options.WindowY = 300;
                Check(dpiApp.RestoreWindowPosition());
                Check(lastApplied.Left == 2400 && lastApplied.Top == 300 &&
                    lastApplied.Width == 932 && lastApplied.Height == 1056);

                // Simulate unplugging the 200% right monitor -> EnsureWindowOnScreen clamps onto 100% primary
                dpiApp.GetMonitors = () => new[] { left150, main100 };
                dpiApp.GetWindowPixelRect = () => lastApplied;
                dpiApp.EnsureWindowOnScreen();
                Check(lastApplied.Left == 1920 - 466 && lastApplied.Top == 300 &&
                    lastApplied.Width == 466 && lastApplied.Height == 528);
            }
            finally { dpiApp.window.Close(); }

            Console.WriteLine("PASS window position memory: center default, persist/restore, minimize guard, out-of-bounds & mixed-DPI clamping");
        }
        finally
        {
            if (File.Exists(tempSettings)) File.Delete(tempSettings);
        }
    }

    static void TestSmartTopmost(App app, Preview demo)
    {
        var w = app.window;
        var engine = app.engine;
        var pin = (ToggleButton)w.FindName("Pin");
        var pinAngle = (RotateTransform)w.FindName("PinAngle");
        var hint = (TextBlock)w.FindName("Hint");
        var pinToggle = (IToggleProvider)new ToggleButtonAutomationPeer(pin);
        var tempSettings = Path.Combine(Path.GetFullPath("output"), "pin-settings-" + Guid.NewGuid().ToString("N") + ".json");
        var originalSendToBottom = app.SendToBottom;
        int bottomCalls = 0;
        app.SendToBottom = () => bottomCalls++;
        app.SettingsFile = tempSettings;
        Action<string> flow = phase => {
            engine.Error = 0;
            demo.Session.phase = phase;
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow, Flow = demo.Session });
        };
        try
        {
            // Default preference is Pinned = true
            flow("Lobby");
            Check(app.options.Pinned && w.Topmost && pin.IsChecked == true &&
                pinToggle.ToggleState == ToggleState.On && pinAngle.Angle == 0 && bottomCalls == 0);

            // Enter GameStart -> auto-unpin + send to bottom once, keep user preference = true
            flow("GameStart");
            Check(!w.Topmost && app.options.Pinned && pin.IsChecked == true &&
                app.IsTopmostSuppressed && bottomCalls == 1 && pinAngle.Angle == 35);
            Check(pin.ToolTip.ToString().Contains("对局中已自动取消置顶") &&
                hint.Text.Contains("对局中已自动取消置顶"));

            // Continuing in-game phases or repeated refreshes must NOT call SendToBottom again
            flow("InProgress");
            flow("Reconnect");
            engine.Changed();
            engine.StatusChanged();
            Check(!w.Topmost && app.options.Pinned && app.IsTopmostSuppressed && bottomCalls == 1);

            // Returning to every non-game phase restores Topmost = true
            foreach (string outPhase in new[] { "WaitingForStats", "PreEndOfGame", "EndOfGame",
                "Lobby", "Matchmaking", "ReadyCheck", "ChampSelect", "None" })
            {
                flow(outPhase);
                Check(w.Topmost && !app.IsTopmostSuppressed && pinAngle.Angle == 0 && bottomCalls == 1);
                if (outPhase != "None")
                {
                    flow(outPhase == "Lobby" ? "Reconnect" : "InProgress");
                    Check(!w.Topmost && app.IsTopmostSuppressed);
                    bottomCalls = 1;
                }
            }

            // Disconnecting during match also restores Topmost = true
            flow("InProgress");
            Check(!w.Topmost && app.IsTopmostSuppressed);
            engine.Error = -1;
            engine.Phase = "";
            engine.Changed();
            Check(w.Topmost && !app.IsTopmostSuppressed && pinAngle.Angle == 0);

            // Manual toggle OFF persists and stays OFF during and after match
            flow("Lobby");
            int callsBefore = bottomCalls;
            pinToggle.Toggle();
            Check(!app.options.Pinned && !w.Topmost && pinToggle.ToggleState == ToggleState.Off &&
                pinAngle.Angle == 35 && !Options.Read(tempSettings).Pinned);
            flow("InProgress");
            Check(!w.Topmost && !app.options.Pinned && !app.IsTopmostSuppressed &&
                bottomCalls == callsBefore + 1 && !pin.ToolTip.ToString().Contains("对局中已自动取消置顶"));
            foreach (string outPhase in new[] { "EndOfGame", "Lobby", "None" })
            {
                flow(outPhase);
                Check(!w.Topmost && !app.options.Pinned);
            }

            // Enabling preference while in-game stays non-topmost during game and restores after
            flow("InProgress");
            callsBefore = bottomCalls;
            pinToggle.Toggle();
            Check(app.options.Pinned && Options.Read(tempSettings).Pinned &&
                !w.Topmost && app.IsTopmostSuppressed && bottomCalls == callsBefore);
            flow("EndOfGame");
            Check(w.Topmost && !app.IsTopmostSuppressed && pinAngle.Angle == 0);

            // Disabling preference while in-game cancels post-game restoration
            flow("GameStart");
            Check(!w.Topmost && app.IsTopmostSuppressed);
            pinToggle.Toggle();
            Check(!app.options.Pinned && !Options.Read(tempSettings).Pinned && !app.IsTopmostSuppressed);
            flow("Lobby");
            Check(!w.Topmost && !app.options.Pinned);

            // Restore Pinned = true for subsequent tests
            pinToggle.Toggle();
            Check(w.Topmost && app.options.Pinned);
            Console.WriteLine("PASS smart topmost: default pin, manual toggle persistence, in-game auto-unpin/sink, post-game & disconnect restore");
        }
        finally
        {
            app.SendToBottom = originalSendToBottom;
            app.SettingsFile = null;
            if (File.Exists(tempSettings)) File.Delete(tempSettings);
        }
    }

    static Button FindButtonByAutomationName(DependencyObject root, string exactName)
    {
        if (root == null) return null;
        var btn = root as Button;
        if (btn != null && AutomationProperties.GetName(btn) == exactName) return btn;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var found = FindButtonByAutomationName(VisualTreeHelper.GetChild(root, i), exactName);
            if (found != null) return found;
        }
        return null;
    }

    static Border FindBenchOverlayBadge(Button benchButton, string tag)
    {
        var stack = (StackPanel)benchButton.Content;
        var portrait = (Border)stack.Children[0];
        var overlay = (Grid)portrait.Child;
        return overlay.Children.OfType<Border>().Single(b => Equals(b.Tag, tag));
    }

    static Border FindWishlistBadge(Button benchButton)
    {
        return FindBenchOverlayBadge(benchButton, "WishlistBadge");
    }

    static Border FindReservedBadge(Button benchButton)
    {
        return FindBenchOverlayBadge(benchButton, "ReservedBadge");
    }

    static async Task TestWishlistUiAndFlow(App app, Preview demo)
    {
        var w = app.window;
        var engine = app.engine;
        var grid = (UniformGrid)w.FindName("Bench");
        var tip = (TextBlock)w.FindName("Tip");
        var wishBtn = (Button)w.FindName("WishlistBtn");
        var wishBtnText = (TextBlock)w.FindName("WishlistBtnText");
        var resumeBtn = (Button)w.FindName("ResumeWishlist");
        var mint = (Brush)w.Resources["Mint"];
        var goldSubtle = (Brush)w.Resources["GoldSubtle"];
        var tempSettings = Path.Combine(Path.GetFullPath("output"), "wishlist-settings-" + Guid.NewGuid().ToString("N") + ".json");
        app.SettingsFile = tempSettings;

        try
        {
            // Put app in ChampSelect with known heroes: Current=103, Bench={81,222,99,157}
            long now = Math.Max(100000, engine.NowMs() + 5000);
            engine.NowMs = () => now;
            engine.DelayAsync = (ms, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct);
            demo.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue } } };
            demo.Heroes = new[] { 103, 81, 222, 99, 157 };
            engine.Error = 0;
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow, Flow = demo.Session });
            await engine.Poll();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            Check(wishBtnText.Text == "心愿单" && wishBtn.ActualHeight >= 24 && resumeBtn.Visibility == Visibility.Collapsed);
            CheckHit(w, wishBtn);

            // 1. Open Wishlist management panel via button click
            ((IInvokeProvider)new ButtonAutomationPeer(wishBtn)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var panel = app.WishlistPanel;
            Check(panel != null && panel.IsVisible && panel.AutoToggle.IsChecked == false);
            panel.UpdateLayout();

            // P1-4: Empty search collapses search scroll so vertical space belongs to priority list
            Check(panel.SearchScroll.Visibility == Visibility.Collapsed &&
                panel.SearchDivider.Visibility == Visibility.Collapsed);
            // P1-2: SearchFrame has mouse-over and keyboard-focus-within triggers for focus ring
            Check(panel.SearchFrame.Style != null &&
                panel.SearchFrame.Style.Triggers.OfType<Trigger>().Any(t => t.Property == UIElement.IsKeyboardFocusWithinProperty));
            // P1-3 + v1.8.2: Child height constrained within regular (466x528), compact (390x378) and 1080p@200% owners
            var origMonitors = app.GetMonitors;
            var origRect = app.GetWindowPixelRect;
            var origApplyChild = app.ApplyChildPixelRect;
            try
            {
                PixelRect placedChild = default(PixelRect);
                var mon100 = new[] { new MonitorBounds(new PixelRect(0, 0, 1920, 1040), 96, 96) };
                app.GetMonitors = () => mon100;
                app.ApplyChildPixelRect = (child, rect) => placedChild = rect;

                // Regular 466x528 owner: WishlistWindow sits cleanly inside owner vertical & horizontal edges
                var regOwner = new PixelRect(400, 200, 866, 728);
                app.GetWindowPixelRect = () => regOwner;
                panel.ClampToMonitor(true);
                Check(panel.Height == 460 && panel.Height < regOwner.Height &&
                    placedChild.Top >= regOwner.Top && placedChild.Bottom <= regOwner.Bottom &&
                    placedChild.Left >= regOwner.Left && placedChild.Right <= regOwner.Right &&
                    panel.SearchScroll.MaxHeight == 120);

                // Compact 390x378 owner: WishlistWindow shrinks to 374x362, never protruding above/below owner
                var cmpOwner = new PixelRect(400, 200, 790, 578);
                app.GetWindowPixelRect = () => cmpOwner;
                panel.ClampToMonitor(true);
                panel.UpdateLayout();
                Check(panel.Height == 362 && panel.Height <= cmpOwner.Height &&
                    panel.Width == 374 && panel.Width <= cmpOwner.Width &&
                    placedChild.Top >= cmpOwner.Top && placedChild.Bottom <= cmpOwner.Bottom &&
                    placedChild.Left >= cmpOwner.Left && placedChild.Right <= cmpOwner.Right &&
                    panel.SearchScroll.MaxHeight == 80 && panel.WishlistScroll.ActualHeight > 0);

                // Multi-monitor high-DPI 1080p@200%: stays within realistic 466x500 DIP (932x1000 px) owner & work area
                var owner200 = new PixelRect(988, 0, 1920, 1000);
                app.GetMonitors = () => new[] { new MonitorBounds(new PixelRect(0, 0, 1920, 1000), 192, 192) };
                app.GetWindowPixelRect = () => owner200;
                panel.ClampToMonitor(true);
                Check(panel.Height <= 484 && panel.Height >= 340 &&
                    placedChild.Left >= owner200.Left && placedChild.Right <= owner200.Right &&
                    placedChild.Top >= owner200.Top && placedChild.Bottom <= owner200.Bottom &&
                    placedChild.Height == (int)Math.Round(panel.Height * 2.0));
            }
            finally
            {
                app.GetMonitors = origMonitors;
                app.GetWindowPixelRect = origRect;
                app.ApplyChildPixelRect = origApplyChild;
                panel.ClampToMonitor(true);
            }

            // P1-1: Verify search debounce works and SearchResultsPanel shows "ID N" (not "#N")
            string name81 = app.heroes.Name(81);
            panel.SearchBox.Text = name81;
            var debounceSw = System.Diagnostics.Stopwatch.StartNew();
            while (panel.SearchScroll.Visibility != Visibility.Visible && debounceSw.ElapsedMilliseconds < 1500)
            {
                await Task.Delay(25);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
            Check(panel.SearchScroll.Visibility == Visibility.Visible);
            var addEz = FindButtonByAutomationName(panel.SearchResultsPanel, "添加" + name81);
            Check(addEz != null && addEz.IsEnabled && addEz.Height >= 24);
            // Verify ID disambiguation (shows "ID 81" rather than "#81")
            var firstSearchCard = (Border)panel.SearchResultsPanel.Children[0];
            var searchInfoGrid = (Grid)((Grid)firstSearchCard.Child).Children[1];
            var idLabel = searchInfoGrid.Children.OfType<TextBlock>().Last();
            Check(idLabel.Text == "ID 81");
            ((IInvokeProvider)new ButtonAutomationPeer(addEz)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            panel.SearchBox.Text = "暴走萝莉"; // Title search for Jinx (222)
            panel.FlushSearchNow();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var addJinx = FindButtonByAutomationName(panel.SearchResultsPanel, "添加金克丝");
            Check(addJinx != null && addJinx.IsEnabled);
            ((IInvokeProvider)new ButtonAutomationPeer(addJinx)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            panel.SearchBox.Text = "ID 99"; // Supports both "ID 99" and "99"
            panel.FlushSearchNow();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var addLux = FindButtonByAutomationName(panel.SearchResultsPanel, "添加拉克丝");
            Check(addLux != null && addLux.IsEnabled);
            ((IInvokeProvider)new ButtonAutomationPeer(addLux)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            Check(app.options.Wishlist.SequenceEqual(new[] { 81, 222, 99 }));
            Check(Options.Read(tempSettings).Wishlist.SequenceEqual(new[] { 81, 222, 99 }));
            Check(wishBtnText.Text == "心愿 3");

            // P1-1: Unrelated App.Render() and icon updates must NOT rebuild WishlistWindow visual trees
            int wishBuildsBefore = panel.WishlistRebuildCount;
            int searchBuildsBefore = panel.SearchRebuildCount;
            engine.Changed();
            engine.StatusChanged();
            app.heroes.Updated(81);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(panel.WishlistRebuildCount == wishBuildsBefore && panel.SearchRebuildCount == searchBuildsBefore);

            // 2. P0-2: Verify wishlist-only bench cards (subtle 1px Gold border + Gold #N badge + White name, NO ReservedBadge)
            Check(!app.options.AutoWishlist && engine.Reserved == 0);
            var btn81 = grid.Children.OfType<Button>().Single(b => (int)b.Tag == 81);
            var btn222 = grid.Children.OfType<Button>().Single(b => (int)b.Tag == 222);
            var btn99 = grid.Children.OfType<Button>().Single(b => (int)b.Tag == 99);
            var btn157 = grid.Children.OfType<Button>().Single(b => (int)b.Tag == 157);
            var portrait81 = (Border)((StackPanel)btn81.Content).Children[0];
            var label81 = (TextBlock)((StackPanel)btn81.Content).Children[1];
            var portrait222 = (Border)((StackPanel)btn222.Content).Children[0];
            var label222 = (TextBlock)((StackPanel)btn222.Content).Children[1];
            var portrait157 = (Border)((StackPanel)btn157.Content).Children[0];
            var badge81 = FindWishlistBadge(btn81);
            var badge222 = FindWishlistBadge(btn222);
            var badge99 = FindWishlistBadge(btn99);
            var badge157 = FindWishlistBadge(btn157);
            var reserved81 = FindReservedBadge(btn81);
            var reserved222 = FindReservedBadge(btn222);

            Check(portrait81.BorderBrush == goldSubtle && portrait81.BorderThickness.Left == 1 &&
                label81.Foreground == Brushes.White &&
                badge81.Visibility == Visibility.Visible && ((TextBlock)badge81.Child).Text == "#1" &&
                reserved81.Visibility == Visibility.Collapsed);
            Check(portrait222.BorderBrush == goldSubtle && portrait222.BorderThickness.Left == 1 &&
                label222.Foreground == Brushes.White &&
                badge222.Visibility == Visibility.Visible && ((TextBlock)badge222.Child).Text == "#2" &&
                reserved222.Visibility == Visibility.Collapsed);
            Check(badge99.Visibility == Visibility.Visible && ((TextBlock)badge99.Child).Text == "#3");
            Check(portrait157.BorderBrush == Brushes.Transparent && portrait157.BorderThickness.Left == 0 &&
                badge157.Visibility == Visibility.Collapsed);
            Capture(w, "wishlist-highlight");

            // 3. Wishlist ordering uses a dedicated drag handle; delete remains a separate action.
            panel.UpdateLayout();
            var delLuxBtn = FindButtonByAutomationName(panel.WishlistItemsPanel, "删除拉克丝");
            var reorderLuxBtn = FindButtonByAutomationName(panel.WishlistItemsPanel, "拖动或使用 Ctrl+方向键调整拉克丝");
            Check(delLuxBtn != null && delLuxBtn.Height >= 24 && delLuxBtn.Margin.Left >= 8 &&
                reorderLuxBtn != null && reorderLuxBtn.Height >= 24 && reorderLuxBtn.Cursor == Cursors.SizeAll);

            Check(AutomationProperties.GetName(reorderLuxBtn).Contains("Ctrl+方向键"));
            Check(panel.KeyboardReorder(99, Key.Home, ModifierKeys.Control) &&
                app.options.Wishlist.SequenceEqual(new[] { 99, 81, 222 }) &&
                Options.Read(tempSettings).Wishlist.SequenceEqual(new[] { 99, 81, 222 }));
            Check(!panel.KeyboardReorder(99, Key.Up, ModifierKeys.Control) &&
                app.options.Wishlist.SequenceEqual(new[] { 99, 81, 222 }));
            panel.UpdateLayout();
            CaptureElement((FrameworkElement)panel.Content, "wishlist-order");
            Check(panel.ReorderDrop(99, 2) && app.options.Wishlist.SequenceEqual(new[] { 81, 222, 99 }) &&
                Options.Read(tempSettings).Wishlist.SequenceEqual(new[] { 81, 222, 99 }));
            Check(!panel.ReorderDrop(99, 2) && app.options.Wishlist.SequenceEqual(new[] { 81, 222, 99 }));

            panel.UpdateLayout();
            ((IInvokeProvider)new ButtonAutomationPeer(FindButtonByAutomationName(panel.WishlistItemsPanel, "删除拉克丝"))).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.options.Wishlist.SequenceEqual(new[] { 81, 222 }) &&
                Options.Read(tempSettings).Wishlist.SequenceEqual(new[] { 81, 222 }) &&
                wishBtnText.Text == "心愿 2" &&
                badge99.Visibility == Visibility.Collapsed);

            // P1-7: Inline 2-step Clear confirmation (first click arms, second click clears)
            panel.ClearConfirmTimeoutMs = 3000;
            Check(!panel.IsClearConfirming && panel.ClearAllButton.Height >= 24);
            ((IInvokeProvider)new ButtonAutomationPeer(panel.ClearAllButton)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(panel.IsClearConfirming && panel.ClearAllButton.Content.ToString() == "确认清空？" &&
                app.options.Wishlist.SequenceEqual(new[] { 81, 222 }));
            // Timeout resets confirmation safely without clearing
            panel.ClearConfirmTimeoutMs = 200;
            panel.PreviewKeyDown += delegate { }; // keep active
            panel.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel), 0, Key.Escape)
                { RoutedEvent = UIElement.PreviewKeyDownEvent });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!panel.IsClearConfirming && panel.IsVisible && panel.ClearAllButton.Content.ToString() == "清空" &&
                app.options.Wishlist.SequenceEqual(new[] { 81, 222 }));

            // 4. Enable AutoWishlist toggle -> persists & auto-reserves cooling #1 (81) with distinct Mint encoding
            var autoPeer = (IToggleProvider)new CheckBoxAutomationPeer(panel.AutoToggle);
            autoPeer.Toggle();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.options.AutoWishlist && Options.Read(tempSettings).AutoWishlist);
            Check(engine.Reserved == 81 && engine.ReservedByWishlist && engine.ReservedWishlistRank == 1);
            Check(tip.Text.Contains("心愿 #1") && tip.Text.Contains("自动预约") && tip.Foreground == mint);
            // P0-2: Reserved #1 has Mint 2px border + "已预约" pill + Mint label AND keeps Gold #1 badge,
            // while non-reserved #2 keeps subtle 1px Gold border + White label + no ReservedBadge
            Check(portrait81.BorderBrush == mint && portrait81.BorderThickness.Left == 2 &&
                label81.Foreground == mint &&
                reserved81.Visibility == Visibility.Visible && ((TextBlock)reserved81.Child).Text == "已预约" &&
                badge81.Visibility == Visibility.Visible && ((TextBlock)badge81.Child).Text == "#1");
            Check(portrait222.BorderBrush == goldSubtle && portrait222.BorderThickness.Left == 1 &&
                label222.Foreground == Brushes.White && reserved222.Visibility == Visibility.Collapsed);

            // Second-click ClearAll actually empties the wishlist cleanly
            panel.ClearConfirmTimeoutMs = 3000;
            ((IInvokeProvider)new ButtonAutomationPeer(panel.ClearAllButton)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(panel.IsClearConfirming);
            ((IInvokeProvider)new ButtonAutomationPeer(panel.ClearAllButton)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!panel.IsClearConfirming && app.options.Wishlist.Length == 0 && engine.Reserved == 0);

            // Restore {81, 222} to test pause & resume flow
            app.options.Wishlist = new[] { 81, 222 };
            engine.UpdateWishlist();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(engine.Reserved == 81);

            // Close wishlist panel -> verifies clean release
            panel.Close();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.WishlistPanel == null);

            // 5. Clicking auto-reserved #1 cancels it, pauses match, shows paused tip & >=24px Resume button
            btn81.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(engine.Reserved == 0 && engine.WishlistPausedForMatch);
            Check(resumeBtn.Visibility == Visibility.Visible && resumeBtn.ActualHeight >= 24 && tip.Text.Contains("已暂停"));
            CheckHit(w, resumeBtn);
            Capture(w, "wishlist-paused");

            // Clicking ResumeWishlist resumes match and immediately re-reserves #1
            ((IInvokeProvider)new ButtonAutomationPeer(resumeBtn)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!engine.WishlistPausedForMatch && resumeBtn.Visibility == Visibility.Collapsed);
            Check(engine.Reserved == 81 && engine.ReservedByWishlist && engine.ReservedWishlistRank == 1);

            // Clean up wishlist settings before subsequent tests
            app.options.AutoWishlist = false;
            app.options.Wishlist = new int[0];
            engine.UpdateWishlist();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(engine.Reserved == 0 && wishBtnText.Text == "心愿单");

            Console.WriteLine("PASS wishlist UI: dual-dimension bench encoding, decoupled refresh, focus retention, empty collapse, ID disambiguation, 2-step clear & DPI clamp");
        }
        finally
        {
            if (app.WishlistPanel != null) app.WishlistPanel.Close();
            app.options.AutoWishlist = false;
            app.options.Wishlist = new int[0];
            engine.UpdateWishlist();
            app.SettingsFile = null;
            if (File.Exists(tempSettings)) File.Delete(tempSettings);
        }
    }

    static async Task TestPollingFallbackIndicator(App app)
    {
        var w = app.window;
        var engine = app.engine;
        var conn = (TextBlock)w.FindName("Connection");
        var light = (System.Windows.Shapes.Ellipse)w.FindName("Light");
        var pin = (ToggleButton)w.FindName("Pin");
        var mint = (Brush)w.Resources["Mint"];
        var gold = (Brush)w.Resources["Gold"];

        engine.Error = 0;
        engine.SetPollingFallback(false);
        engine.Changed();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(conn.Text == "演示模式" && conn.Foreground == mint && light.Fill == mint && conn.ToolTip == null);

        // Entering polling fallback shows restrained Gold status in title bar and fits 390px compact width
        engine.SetPollingFallback(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(conn.Text == "轮询降级中" && conn.Foreground == gold && light.Fill == gold);
        Check(conn.ToolTip != null && conn.ToolTip.ToString().Contains("定时轮询"));
        Capture(w, "polling-fallback");

        app.FitWorkArea(new Size(390, 378));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        w.UpdateLayout();
        var connRight = conn.TranslatePoint(new Point(conn.ActualWidth, 0), w).X;
        var pinLeft = pin.TranslatePoint(new Point(0, 0), w).X;
        Check(connRight < pinLeft - 4);
        app.FitWorkArea(new Size(1024, 768));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        // Disconnection takes precedence over polling fallback display
        engine.Error = -1;
        engine.Changed();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(conn.Text != "轮询降级中" && conn.ToolTip == null);

        // Reconnecting via WS restores normal Mint status automatically
        engine.Error = 0;
        engine.SetPollingFallback(false);
        engine.Changed();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(conn.Text == "演示模式" && conn.Foreground == mint && light.Fill == mint && conn.ToolTip == null);

        Console.WriteLine("PASS polling fallback UI indicator: show in Gold, compact width fit, disconnect precedence, auto-restore");
    }

    sealed class FakeUpdater : IUpdater
    {
        public Version CurrentVersion { get; set; }
        public Func<CancellationToken, Task<UpdateCheckResult>> OnCheck { get; set; }
        public Func<UpdateInfo, string, Action<UpdateProgress>, CancellationToken, Task<UpdateApplyResult>> OnDownload { get; set; }
        public Func<string, string, int, bool> OnLaunch { get; set; }
        public int CheckCalls, DownloadCalls, LaunchCalls;
        public string LastLaunchedStagedPath;

        public FakeUpdater(Version current)
        {
            CurrentVersion = current;
        }

        public Task<UpdateCheckResult> CheckLatestAsync(CancellationToken token)
        {
            CheckCalls++;
            return OnCheck(token);
        }

        public Task<UpdateApplyResult> DownloadAndPrepareAsync(
            UpdateInfo release, string targetExePath, Action<UpdateProgress> onProgress, CancellationToken token)
        {
            DownloadCalls++;
            return OnDownload(release, targetExePath, onProgress, token);
        }

        public bool LaunchReplacement(string targetExePath, string stagedPath, int currentPid, out string errorMessage)
        {
            LaunchCalls++;
            LastLaunchedStagedPath = stagedPath;
            errorMessage = null;
            if (OnLaunch != null)
            {
                bool ok = OnLaunch(targetExePath, stagedPath, currentPid);
                if (!ok) errorMessage = "模拟替换失败";
                return ok;
            }
            return true;
        }

        public void Dispose() { }
    }

    static async Task TestUpdaterUiAndFlows(App app)
    {
        var w = app.window;
        var banner = (Border)w.FindName("UpdateBanner");
        var badgeBtn = (Button)w.FindName("UpdateBadgeBtn");
        var statusText = (TextBlock)w.FindName("UpdateStatus");
        var nowBtn = (Button)w.FindName("UpdateNowBtn");
        var notesBtn = (Button)w.FindName("UpdateNotesBtn");
        var ignoreBtn = (Button)w.FindName("IgnoreUpdateBtn");
        var cancelBtn = (Button)w.FindName("CancelUpdateBtn");
        var closeBtn = (Button)w.FindName("CloseUpdateBtn");
        var moreBtn = (Button)w.FindName("MoreBtn");
        var checkBtn = (Button)w.FindName("CheckUpdateBtn");
        var checkUpdatesToggle = (CheckBox)w.FindName("CheckUpdates");
        var progressWrap = (Border)w.FindName("UpdateProgressWrap");
        var benchScroll = (ScrollViewer)w.FindName("BenchScroll");
        var logs = (StackPanel)w.FindName("Logs");
        var danger = (Brush)w.Resources["Danger"];

        var origUpdater = app.UpdaterClient;
        var origBrowser = app.OpenBrowser;
        var origExit = app.RequestAppExit;
        var origExePath = app.GetCurrentExecutablePath;
        var origAutoEnabled = app.AutoUpdateEnabled;
        var origAutoDelay = app.AutoUpdateDelayMs;
        var origDismissMs = app.UpToDateAutoDismissMs;
        var tempSettings = Path.Combine(Path.GetFullPath("output"), "updater-settings-" + Guid.NewGuid().ToString("N") + ".json");
        app.SettingsFile = tempSettings;

        try
        {
            // 0. Demo mode has no real updater client and stays completely offline; settings reachable via MoreMenu
            Check(origUpdater == null && !origAutoEnabled && banner.Visibility == Visibility.Collapsed &&
                badgeBtn.Visibility == Visibility.Collapsed);
            Check(checkUpdatesToggle.IsChecked == true);
            CheckHit(w, moreBtn);
            app.SetMoreMenuOpen(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            CheckHit(w, checkUpdatesToggle);
            CheckHit(w, checkBtn);

            // Toggle CheckUpdates persists to settings.json
            var checkUpdatesPeer = (IToggleProvider)new CheckBoxAutomationPeer(checkUpdatesToggle);
            checkUpdatesPeer.Toggle();
            Check(!app.options.CheckUpdates && !Options.Read(tempSettings).CheckUpdates);
            checkUpdatesPeer.Toggle();
            Check(app.options.CheckUpdates && Options.Read(tempSettings).CheckUpdates);
            app.SetMoreMenuOpen(false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var release = new UpdateInfo
            {
                TagName = "v1.9.0",
                Version = new Version(1, 9, 0, 0),
                ReleaseUrl = "https://github.com/zeqino/hex-swap/releases/tag/v1.9.0",
                ExeDownloadUrl = "https://github.com/zeqino/hex-swap/releases/download/v1.9.0/HexSwap.exe",
                SumsDownloadUrl = "https://github.com/zeqino/hex-swap/releases/download/v1.9.0/SHA256SUMS.txt",
                ExeSize = 5120000
            };

            var openedUrls = new System.Collections.Generic.List<string>();
            int exitCalls = 0;
            var fake = new FakeUpdater(new Version(1, 8, 2, 0));
            app.UpdaterClient = fake;
            app.OpenBrowser = url => openedUrls.Add(url);
            app.RequestAppExit = () => exitCalls++;
            app.GetCurrentExecutablePath = () => @"C:\Temp\HexSwap.exe";
            app.AutoUpdateEnabled = true;
            app.AutoUpdateDelayMs = 0;

            // Populate full 10-hero bench so P0-1 zero-clipping regression is verified under worst-case load
            UpdateBench(app, 81, 222, 99, 157, 22, 64, 51, 202, 412, 55);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            // 1. Auto check during ChampSelect shows quiet title-bar badge without covering logs; clicking badge expands overlay
            fake.OnCheck = ct => Task.FromResult(new UpdateCheckResult
            {
                Status = UpdateCheckStatus.UpdateAvailable,
                CurrentVersion = fake.CurrentVersion,
                Latest = release
            });
            await app.RunAutoUpdateCheckAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(badgeBtn.Visibility == Visibility.Visible && badgeBtn.Content.ToString().Contains("v1.9.0") &&
                banner.Visibility == Visibility.Collapsed);
            CheckHit(w, badgeBtn);

            ((IInvokeProvider)new ButtonAutomationPeer(badgeBtn)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(banner.Visibility == Visibility.Visible && statusText.Text.Contains("v1.9.0") &&
                statusText.Text.Contains("4.9 MB"));
            Check(nowBtn.ActualHeight >= 24 && notesBtn.ActualHeight >= 24 && ignoreBtn.ActualHeight >= 24);
            CheckHit(w, nowBtn);
            CheckHit(w, notesBtn);
            CheckHit(w, ignoreBtn);
            // P0-1: Regular 466x528 with 10 heroes + UpdateBanner visible must have ScrollableHeight == 0!
            w.UpdateLayout();
            Check(benchScroll.ScrollableHeight == 0);
            Capture(w, "update-available");

            // P0-1: Compact 390x378 with 10 heroes + UpdateBanner visible keeps full Row 1 visible (>= 97px viewport)
            app.FitWorkArea(new Size(390, 378));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            w.UpdateLayout();
            Check(benchScroll.ViewportHeight >= 97);
            CheckHit(w, nowBtn);
            CheckHit(w, notesBtn);
            CheckHit(w, ignoreBtn);
            Capture(w, "update-available-compact");
            app.FitWorkArea(new Size(1024, 768));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            // Clicking "查看日志" opens official GitHub Release URL
            ((IInvokeProvider)new ButtonAutomationPeer(notesBtn)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(openedUrls.Count == 1 && openedUrls[0] == release.ReleaseUrl);

            // 2. Clicking "忽略此版" persists IgnoredUpdateVersion and hides banner & badge; next auto-check stays hidden
            ((IInvokeProvider)new ButtonAutomationPeer(ignoreBtn)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(banner.Visibility == Visibility.Collapsed && badgeBtn.Visibility == Visibility.Collapsed &&
                app.options.IgnoredUpdateVersion == "v1.9.0" &&
                Options.Read(tempSettings).IgnoredUpdateVersion == "v1.9.0");

            await app.RunAutoUpdateCheckAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(banner.Visibility == Visibility.Collapsed && badgeBtn.Visibility == Visibility.Collapsed);

            // 3. Manual check bypasses IgnoredUpdateVersion and shows new version banner directly
            app.SetMoreMenuOpen(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            ((IInvokeProvider)new ButtonAutomationPeer(checkBtn)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!app.IsMoreMenuOpen && banner.Visibility == Visibility.Visible && statusText.Text.Contains("v1.9.0"));

            // 4. Manual check: UpToDate auto-dismisses after timeout (P2-1); Failed stays silent on auto-check
            fake.OnCheck = ct => Task.FromResult(new UpdateCheckResult
            {
                Status = UpdateCheckStatus.UpToDate,
                CurrentVersion = fake.CurrentVersion
            });
            app.UpToDateAutoDismissMs = 150;
            await app.CheckForUpdatesAsync(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(banner.Visibility == Visibility.Visible && statusText.Text.Contains("已是最新版 v1.8.2") &&
                nowBtn.Visibility == Visibility.Collapsed);
            var dismissSw = System.Diagnostics.Stopwatch.StartNew();
            while (banner.Visibility != Visibility.Collapsed && dismissSw.ElapsedMilliseconds < 1500)
            {
                await Task.Delay(25);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
            Check(banner.Visibility == Visibility.Collapsed);
            app.UpToDateAutoDismissMs = origDismissMs;

            fake.OnCheck = ct => Task.FromResult(new UpdateCheckResult
            {
                Status = UpdateCheckStatus.Failed,
                CurrentVersion = fake.CurrentVersion,
                ErrorMessage = "请求超时"
            });
            int logCountBeforeSilent = logs.Children.Count;
            await app.RunAutoUpdateCheckAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(banner.Visibility == Visibility.Collapsed && logs.Children.Count == logCountBeforeSilent);

            await app.CheckForUpdatesAsync(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(banner.Visibility == Visibility.Visible && statusText.Text.Contains("检查失败") &&
                statusText.Text.Contains("请求超时") && statusText.Foreground == danger);
            ((IInvokeProvider)new ButtonAutomationPeer(closeBtn)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(banner.Visibility == Visibility.Collapsed);

            // 5. P2-1: Downloading shows active Cancel button; cancelling aborts ONLY download child CTS so retry works
            fake.OnCheck = ct => Task.FromResult(new UpdateCheckResult
            {
                Status = UpdateCheckStatus.UpdateAvailable,
                CurrentVersion = fake.CurrentVersion,
                Latest = release
            });
            await app.CheckForUpdatesAsync(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(banner.Visibility == Visibility.Visible);

            var cancelGate = new TaskCompletionSource<UpdateApplyResult>();
            fake.OnDownload = (rel, exePath, onProg, ct) => {
                onProg(new UpdateProgress { Stage = UpdateStage.DownloadingBinary, Percent = 18, BytesReceived = 900000, TotalBytes = 5000000 });
                ct.Register(() => cancelGate.TrySetCanceled());
                return cancelGate.Task;
            };
            ((IInvokeProvider)new ButtonAutomationPeer(nowBtn)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(cancelBtn.Visibility == Visibility.Visible && cancelBtn.IsEnabled && cancelBtn.ActualHeight >= 24 &&
                progressWrap.Visibility == Visibility.Visible && !nowBtn.IsEnabled);
            CheckHit(w, cancelBtn);
            ((IInvokeProvider)new ButtonAutomationPeer(cancelBtn)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(nowBtn.IsEnabled && cancelBtn.Visibility == Visibility.Collapsed &&
                statusText.Text.Contains("v1.9.0") && statusText.Text.Contains("4.9 MB"));

            // Retry download through to ReadyToRestart
            var dlGate = new TaskCompletionSource<UpdateApplyResult>();
            Action<UpdateProgress> capturedProgress = null;
            fake.OnDownload = (rel, exePath, onProg, ct) => {
                capturedProgress = onProg;
                onProg(new UpdateProgress { Stage = UpdateStage.DownloadingBinary, Percent = 42, BytesReceived = 2100000, TotalBytes = 5000000 });
                return dlGate.Task;
            };
            ((IInvokeProvider)new ButtonAutomationPeer(nowBtn)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            // Second click while downloading is ignored (button disabled + guard)
            nowBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(fake.DownloadCalls == 2 && !nowBtn.IsEnabled && !checkBtn.IsEnabled &&
                progressWrap.Visibility == Visibility.Visible && statusText.Text.Contains("42%"));
            Capture(w, "update-progress");

            capturedProgress(new UpdateProgress { Stage = UpdateStage.Verifying, Percent = 100 });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(statusText.Text.Contains("SHA-256"));

            dlGate.SetResult(new UpdateApplyResult
            {
                Status = UpdateApplyStatus.ReadyToRestart,
                StagedPath = @"C:\Temp\HexSwap.exe.update.ok.tmp",
                FallbackUrl = release.ReleaseUrl
            });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(fake.LaunchCalls == 1 && fake.LastLaunchedStagedPath == @"C:\Temp\HexSwap.exe.update.ok.tmp" &&
                exitCalls == 1 && statusText.Text.Contains("重启更新"));

            // 6. Failure (SHA-256 mismatch) uses Danger color, streamlined buttons (重试 + 手动下载 + ×), and fallback works
            app.options.IgnoredUpdateVersion = "";
            var appFail = new App(true, new Demo(), tempSettings);
            var wFail = appFail.window;
            try
            {
                wFail.ShowActivated = false;
                wFail.ShowInTaskbar = false;
                wFail.WindowStartupLocation = WindowStartupLocation.Manual;
                wFail.Left = -9000;
                wFail.Top = -9000;
                var loadedFail = new TaskCompletionSource<bool>();
                wFail.Loaded += delegate { loadedFail.TrySetResult(true); };
                wFail.Show();
                await loadedFail.Task;

                var failUrls = new System.Collections.Generic.List<string>();
                var fakeFail = new FakeUpdater(new Version(1, 8, 2, 0));
                fakeFail.OnCheck = ct => Task.FromResult(new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpdateAvailable,
                    CurrentVersion = fakeFail.CurrentVersion,
                    Latest = release
                });
                fakeFail.OnDownload = (rel, exePath, onProg, ct) => Task.FromResult(new UpdateApplyResult
                {
                    Status = UpdateApplyStatus.Failed,
                    ErrorMessage = "SHA-256 校验未通过，已删除临时文件",
                    FallbackUrl = release.ReleaseUrl
                });
                appFail.UpdaterClient = fakeFail;
                appFail.OpenBrowser = url => failUrls.Add(url);
                appFail.GetCurrentExecutablePath = () => @"C:\Temp\HexSwap.exe";

                await appFail.CheckForUpdatesAsync(true);
                await appFail.ApplyUpdateAsync();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var failStatus = (TextBlock)wFail.FindName("UpdateStatus");
                var failNowBtn = (Button)wFail.FindName("UpdateNowBtn");
                var failNotesBtn = (Button)wFail.FindName("UpdateNotesBtn");
                var failIgnoreBtn = (Button)wFail.FindName("IgnoreUpdateBtn");
                var failDanger = (Brush)wFail.Resources["Danger"];
                Check(failStatus.Text.Contains("SHA-256") && failStatus.Foreground == failDanger &&
                    failNowBtn.Content.ToString() == "重试" &&
                    failNotesBtn.Content.ToString() == "手动下载" &&
                    failIgnoreBtn.Visibility == Visibility.Collapsed && failUrls.Count == 0);
                ((IInvokeProvider)new ButtonAutomationPeer(failNotesBtn)).Invoke();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(failUrls.Count == 1 && failUrls[0] == release.ReleaseUrl);

                // 7. PermissionDenied automatically falls back to opening Release page in browser
                fakeFail.OnDownload = (rel, exePath, onProg, ct) => Task.FromResult(new UpdateApplyResult
                {
                    Status = UpdateApplyStatus.PermissionDenied,
                    ErrorMessage = "当前目录无写入权限，已为你打开发布页手动下载替换",
                    FallbackUrl = release.ReleaseUrl
                });
                await appFail.ApplyUpdateAsync();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(failStatus.Text.Contains("无写入权限") && failUrls.Count == 2 && failUrls[1] == release.ReleaseUrl);
            }
            finally { wFail.Close(); }

            Console.WriteLine("PASS updater UI: non-squeezing 10-hero overlay, title badge, package size, cancel download, auto-dismiss, Danger error state & fallback");
        }
        finally
        {
            app.UpdaterClient = origUpdater;
            app.OpenBrowser = origBrowser;
            app.RequestAppExit = origExit;
            app.GetCurrentExecutablePath = origExePath;
            app.AutoUpdateEnabled = origAutoEnabled;
            app.AutoUpdateDelayMs = origAutoDelay;
            app.UpToDateAutoDismissMs = origDismissMs;
            app.options.CheckUpdates = true;
            app.options.IgnoredUpdateVersion = "";
            app.SettingsFile = null;
            banner.Visibility = Visibility.Collapsed;
            badgeBtn.Visibility = Visibility.Collapsed;
            ((Grid)w.FindName("HistoryArea")).Visibility = Visibility.Visible;
            app.SetMoreMenuOpen(false);
            if (File.Exists(tempSettings)) File.Delete(tempSettings);
        }
    }

    static async Task TestHelpWindowAndA11y(App app)
    {
        var w = app.window;
        var danger = (Brush)w.Resources["Danger"];
        var field = (Brush)w.Resources["Field"];
        var moreBtn = (Button)w.FindName("MoreBtn");
        var helpBtn = (Button)w.FindName("Help");

        // P1-8: LiveSetting on UpdateStatus, Tip, Connection; FocusVisualStyle=null on buttons/checkboxes/LogText
        Check(AutomationProperties.GetLiveSetting((TextBlock)w.FindName("UpdateStatus")) == AutomationLiveSetting.Polite);
        Check(AutomationProperties.GetLiveSetting((TextBlock)w.FindName("Tip")) == AutomationLiveSetting.Polite);
        Check(AutomationProperties.GetLiveSetting((TextBlock)w.FindName("Connection")) == AutomationLiveSetting.Polite);
        Check(moreBtn.FocusVisualStyle == null && ((CheckBox)w.FindName("AutoAccept")).FocusVisualStyle == null);
        Check(((Button)w.FindName("DelayBtn")).FocusVisualStyle == null &&
            ((Button)w.FindName("DelayPreset0")).FocusVisualStyle == null &&
            ((Button)w.FindName("DelayPresetFast")).FocusVisualStyle == null &&
            ((Button)w.FindName("DelayPresetDefault")).FocusVisualStyle == null &&
            ((CheckBox)w.FindName("DelaySwap")).FocusVisualStyle == null);

        // P0-2: Error log uses Danger brush rather than Gold
        app.engine.Log("测试错误语义色", true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var topLog = (TextBlock)((Grid)((StackPanel)w.FindName("Logs")).Children[0]).Children[1];
        Check(topLog.Foreground == danger && topLog.FocusVisualStyle == null);

        // P1-9: Dark HelpWindow opens via MoreMenu -> Help, clamps on small DPI, closes on Esc
        app.SetMoreMenuOpen(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        ((IInvokeProvider)new ButtonAutomationPeer(helpBtn)).Invoke();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var help = app.HelpPanel;
        Check(help != null && help.IsVisible && !app.IsMoreMenuOpen && help.Background == field &&
            help.VersionBadge.Text == "v1.11.0" && help.BodyScroll != null);

        // v1.8.2: HelpWindow also stays inside regular (466x528) and compact (390x378) owner heights
        var origMonitors = app.GetMonitors;
        var origRect = app.GetWindowPixelRect;
        var origApplyChild = app.ApplyChildPixelRect;
        try
        {
            PixelRect placedHelp = default(PixelRect);
            app.GetMonitors = () => new[] { new MonitorBounds(new PixelRect(0, 0, 1920, 1040), 96, 96) };
            app.ApplyChildPixelRect = (child, rect) => placedHelp = rect;

            var regOwner = new PixelRect(400, 200, 866, 728);
            app.GetWindowPixelRect = () => regOwner;
            help.ClampToMonitor(true);
            Check(help.Height == 460 && placedHelp.Top >= regOwner.Top && placedHelp.Bottom <= regOwner.Bottom &&
                placedHelp.Left >= regOwner.Left && placedHelp.Right <= regOwner.Right);

            var cmpOwner = new PixelRect(400, 200, 790, 578);
            app.GetWindowPixelRect = () => cmpOwner;
            help.ClampToMonitor(true);
            Check(help.Height == 362 && help.Width == 374 &&
                placedHelp.Top >= cmpOwner.Top && placedHelp.Bottom <= cmpOwner.Bottom &&
                placedHelp.Left >= cmpOwner.Left && placedHelp.Right <= cmpOwner.Right);
        }
        finally
        {
            app.GetMonitors = origMonitors;
            app.GetWindowPixelRect = origRect;
            app.ApplyChildPixelRect = origApplyChild;
        }

        help.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(help), 0, Key.Escape)
            { RoutedEvent = UIElement.PreviewKeyDownEvent });
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(app.HelpPanel == null);

        // P1-8: F1 shortcut opens HelpWindow; Esc cancels reservation
        w.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(w), 0, Key.F1)
            { RoutedEvent = UIElement.PreviewKeyDownEvent });
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(app.HelpPanel != null && app.HelpPanel.IsVisible);
        app.HelpPanel.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        Console.WriteLine("PASS dark HelpWindow (with owner height clamp), Danger error logs, LiveSetting, FocusVisualStyle=null & F1/Esc shortcuts");
    }

    static void CheckInteractiveCursor(Control control, string label)
    {
        if (control == null) throw new Exception("Missing control for cursor check: " + label);
        bool original = control.IsEnabled;
        try
        {
            control.IsEnabled = true;
            if (control.Cursor != Cursors.Hand)
                throw new Exception("Expected Hand cursor when enabled on " + label + ", got " + control.Cursor);
            control.IsEnabled = false;
            if (control.Cursor != Cursors.Arrow)
                throw new Exception("Expected Arrow cursor when disabled on " + label + ", got " + control.Cursor);
        }
        finally
        {
            control.IsEnabled = original;
        }
    }

    static async Task TestCursorConsistency(App app, Preview demo)
    {
        var w = app.window;
        var engine = app.engine;
        var grid = (UniformGrid)w.FindName("Bench");

        // 1. All main window buttons & switches
        string[] mainControls =
        {
            "CreateLobby", "Launch", "WishlistBtn", "DelayBtn", "FloatBtn", "MoreBtn", "Pin", "Minimize", "Exit",
            "AutoStatusBtn", "CancelReturn", "ResumeWishlist",
            "UpdateBadgeBtn", "UpdateNowBtn", "UpdateNotesBtn", "IgnoreUpdateBtn", "CancelUpdateBtn", "CloseUpdateBtn",
            "CheckUpdateBtn", "Help",
            "DelayPreset0", "DelayPresetFast", "DelayPresetDefault",
            "DelaySwap", "AutoAccept", "AutoReturn", "AutoExit", "CheckUpdates"
        };
        foreach (string name in mainControls)
            CheckInteractiveCursor((Control)w.FindName(name), "Main." + name);

        // 2. Non-interactive static labels & TextBoxes must not display Hand cursor
        Check(((TextBlock)w.FindName("Current")).Cursor != Cursors.Hand);
        Check(((TextBlock)w.FindName("Phase")).Cursor != Cursors.Hand);
        Check(((TextBlock)w.FindName("Tip")).Cursor != Cursors.Hand);
        var delayMinBox = (TextBox)w.FindName("DelayMin");
        var delayMaxBox = (TextBox)w.FindName("DelayMax");
        Check(delayMinBox.Cursor != Cursors.Hand && delayMaxBox.Cursor != Cursors.Hand);
        bool origMinEnabled = delayMinBox.IsEnabled;
        try
        {
            delayMinBox.IsEnabled = false;
            Check(delayMinBox.Cursor == Cursors.Arrow);
        }
        finally { delayMinBox.IsEnabled = origMinEnabled; }

        // 3. Bench hero buttons: enabled -> Hand, disabled (throttled/pending) -> Arrow
        demo.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue } } };
        demo.Heroes = new[] { 103, 81, 222 };
        engine.Error = 0;
        engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow, Flow = demo.Session });
        await engine.Poll();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(grid.Children.Count >= 2);
        CheckInteractiveCursor((Button)grid.Children[0], "BenchHero[0]");

        // 4. WishlistWindow controls: switch, buttons, search add ("添加" Hand vs "已在 #1" Arrow), reorder buttons
        app.options.Wishlist = new[] { 81, 222 };
        var panel = app.OpenWishlistWindow();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            CheckInteractiveCursor(panel.AutoToggle, "Wishlist.AutoToggle");
            CheckInteractiveCursor(panel.CloseButton, "Wishlist.CloseButton");
            CheckInteractiveCursor(panel.BrowseButton, "Wishlist.BrowseButton");
            CheckInteractiveCursor(panel.ClearSearchButton, "Wishlist.ClearSearchButton");
            CheckInteractiveCursor(panel.ClearAllButton, "Wishlist.ClearAllButton");
            CheckInteractiveCursor(panel.ResumeButton, "Wishlist.ResumeButton");
            Check(panel.SearchBox.Cursor != Cursors.Hand);

            panel.SearchBox.Text = "103";
            panel.FlushSearchNow();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var addEnabled = panel.SearchResultsPanel.Children.OfType<Border>()
                .Select(b => ((Grid)b.Child).Children.OfType<Button>().Single())
                .First(btn => btn.IsEnabled);
            Check(addEnabled.Cursor == Cursors.Hand);

            panel.SearchBox.Text = "81";
            panel.FlushSearchNow();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var addListed = panel.SearchResultsPanel.Children.OfType<Border>()
                .Select(b => ((Grid)b.Child).Children.OfType<Button>().Single())
                .First(btn => !btn.IsEnabled);
            Check(addListed.Cursor == Cursors.Arrow);

            string name81 = app.heroes.Name(81);
            string name222 = app.heroes.Name(222);
            var reorder1 = FindButtonByAutomationName(panel.WishlistItemsPanel, "拖动或使用 Ctrl+方向键调整" + name81);
            var del1 = FindButtonByAutomationName(panel.WishlistItemsPanel, "删除" + name81);
            var reorder2 = FindButtonByAutomationName(panel.WishlistItemsPanel, "拖动或使用 Ctrl+方向键调整" + name222);
            Check(reorder1.IsEnabled && reorder1.Cursor == Cursors.SizeAll &&
                del1.IsEnabled && del1.Cursor == Cursors.Hand &&
                reorder2.IsEnabled && reorder2.Cursor == Cursors.SizeAll);
            CheckInteractiveCursor(del1, "Wishlist.DeleteButton");
        }
        finally
        {
            panel.Close();
            app.options.Wishlist = new int[0];
            engine.UpdateWishlist();
        }
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        // 5. HelpWindow controls
        var help = app.OpenHelpWindow();
        try
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            CheckInteractiveCursor(help.CloseTitleButton, "Help.CloseTitleButton");
            CheckInteractiveCursor(help.CloseFooterButton, "Help.CloseFooterButton");
        }
        finally
        {
            help.Close();
        }
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        Console.WriteLine("PASS hover cursor consistency: all enabled interactive controls use Hand, disabled fall back to Arrow, inputs/labels stay default");
    }

    static async Task TestAutoExitUiAndFlows()
    {
        var tempSettings = Path.Combine(Path.GetFullPath("output"), "autoexit-settings-" + Guid.NewGuid().ToString("N") + ".json");
        var client = new Preview { Session = new Flow { phase = "None", gameData = new GameData() } };
        var app = new App(true, client, tempSettings);
        var w = app.window;
        w.ShowActivated = false;
        w.ShowInTaskbar = false;
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Left = -9000;
        w.Top = -9000;
        try
        {
            var loaded = new TaskCompletionSource<bool>();
            w.Loaded += delegate { loaded.TrySetResult(true); };
            w.Show();
            await loaded.Task;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var accept = (CheckBox)w.FindName("AutoAccept");
            var ret = (CheckBox)w.FindName("AutoReturn");
            var autoExit = (CheckBox)w.FindName("AutoExit");
            var copyChampionName = (CheckBox)w.FindName("CopyChampionName");
            var autoStatusBtn = (Button)w.FindName("AutoStatusBtn");
            var autoStatusText = (TextBlock)w.FindName("AutoStatusText");
            var createBtn = (Button)w.FindName("CreateLobby");
            var reason = (TextBlock)w.FindName("Reason");
            var conn = (TextBlock)w.FindName("Connection");

            // 1. Default AutoExit=false, toggle persistence, and all 8 combinations of 3-item status echo
            Check(autoExit.IsChecked == false && !app.options.AutoExit);
            Check(copyChampionName.IsChecked == false && !app.options.CopyChampionName);
            app.SetMoreMenuOpen(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            VerifyMoreMenuBounds(w, "autoexit-regular-466x528");
            Capture(w, "copy-champion-settings");

            ((IToggleProvider)new CheckBoxAutomationPeer(copyChampionName)).Toggle();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.options.CopyChampionName && Options.Read(tempSettings).CopyChampionName);
            bool clipboardRanOnUiThread = false;
            string phaseBeforeClipboardFailure = app.engine.Phase;
            app.ClipboardWriter = text => { clipboardRanOnUiThread = w.Dispatcher.CheckAccess(); throw new InvalidOperationException("clipboard unavailable"); };
            app.engine.CopyLiveChampionName(103);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(clipboardRanOnUiThread && app.engine.Phase == phaseBeforeClipboardFailure);
            app.ClipboardWriter = text => Clipboard.SetText(text);
            ((IToggleProvider)new CheckBoxAutomationPeer(copyChampionName)).Toggle();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!app.options.CopyChampionName && !Options.Read(tempSettings).CopyChampionName);

            var acceptPeer = (IToggleProvider)new CheckBoxAutomationPeer(accept);
            var returnPeer = (IToggleProvider)new CheckBoxAutomationPeer(ret);
            var exitPeer = (IToggleProvider)new CheckBoxAutomationPeer(autoExit);

            // Toggle AutoExit ON and verify persistence
            exitPeer.Toggle();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.options.AutoExit && Options.Read(tempSettings).AutoExit &&
                autoStatusText.Text == "已开：自动接受 · 随游戏退出");

            // All 3 ON -> verify zero truncation & non-overlap with CreateLobby in both 466x528 and 390x378
            returnPeer.Toggle();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.options.AutoAccept && app.options.AutoReturn && app.options.AutoExit &&
                autoStatusText.Text == "已开：自动接受 · 自动回房 · 随游戏退出");
            await app.engine.Poll();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(createBtn.IsEnabled);

            app.SetMoreMenuOpen(false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            foreach (var sz in new[] { new Size(1024, 768), new Size(390, 378) })
            {
                app.FitWorkArea(sz);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                w.UpdateLayout();
                CheckInsideWindow(w, autoStatusBtn, "all3:" + sz.Width + ":AutoStatusBtn");
                CheckInsideWindow(w, createBtn, "all3:" + sz.Width + ":CreateLobby");
                CheckHit(w, autoStatusBtn);
                CheckHit(w, createBtn);
                var measured = new TextBlock { Text = autoStatusText.Text, FontSize = autoStatusText.FontSize, FontFamily = autoStatusText.FontFamily };
                measured.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Check(measured.DesiredSize.Width <= autoStatusText.ActualWidth + 0.5);
                var statusTl = autoStatusBtn.TranslatePoint(new Point(0, 0), w);
                var statusBr = autoStatusBtn.TranslatePoint(new Point(autoStatusBtn.ActualWidth, autoStatusBtn.ActualHeight), w);
                var createTl = createBtn.TranslatePoint(new Point(0, 0), w);
                var createBr = createBtn.TranslatePoint(new Point(createBtn.ActualWidth, createBtn.ActualHeight), w);
                bool overlap = !(statusBr.X <= createTl.X || createBr.X <= statusTl.X ||
                                 statusBr.Y <= createTl.Y || createBr.Y <= statusTl.Y);
                Check(!overlap);

                app.SetMoreMenuOpen(true);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                VerifyMoreMenuBounds(w, "all3-" + (int)w.ActualWidth + "x" + (int)w.ActualHeight);
                app.SetMoreMenuOpen(false);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
            app.FitWorkArea(new Size(1024, 768));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            // Check remaining combinations: AutoReturn+AutoExit, AutoExit-only, none
            app.SetMoreMenuOpen(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            acceptPeer.Toggle();
            Check(autoStatusText.Text == "已开：自动回房 · 随游戏退出");
            returnPeer.Toggle();
            Check(autoStatusText.Text == "已开：随游戏退出");
            exitPeer.Toggle();
            Check(!app.options.AutoExit && !Options.Read(tempSettings).AutoExit &&
                autoStatusBtn.Visibility == Visibility.Collapsed && autoStatusText.Text == "");
            // Re-enable AutoExit for exit-behavior tests
            exitPeer.Toggle();
            app.SetMoreMenuOpen(false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            // 2. While applyingUpdate == true, disconnecting does NOT trigger RequestAppExit
            int exitCalls = 0;
            long now = 10000;
            app.AutoExitEnabled = true;
            app.RequestAppExit = () => exitCalls++;
            app.engine.NowMs = () => now;
            app.engine.AutoExitGraceMs = 3000;
            app.engine.AutoExitPollMs = 500;
            app.engine.IsGameRunning = () => false;
            app.engine.DelayAsync = (ms, ct) => { now += ms; return Task.FromResult(0); };

            var release = new UpdateInfo
            {
                TagName = "v2.0.0",
                Version = new Version(2, 0, 0, 0),
                ReleaseUrl = "https://github.com/zeqino/hex-swap/releases/tag/v2.0.0",
                ExeDownloadUrl = "https://github.com/zeqino/hex-swap/releases/download/v2.0.0/HexSwap.exe",
                SumsDownloadUrl = "https://github.com/zeqino/hex-swap/releases/download/v2.0.0/SHA256SUMS.txt",
                ExeSize = 5120000
            };
            var dlGate = new TaskCompletionSource<UpdateApplyResult>();
            var fakeUpdater = new FakeUpdater(new Version(1, 9, 0, 0))
            {
                OnCheck = ct => Task.FromResult(new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpdateAvailable,
                    CurrentVersion = new Version(1, 9, 0, 0),
                    Latest = release
                }),
                OnDownload = (rel, exePath, onProg, ct) => {
                    onProg(new UpdateProgress { Stage = UpdateStage.DownloadingBinary, Percent = 30, BytesReceived = 1500000, TotalBytes = 5000000 });
                    ct.Register(() => dlGate.TrySetCanceled());
                    return dlGate.Task;
                }
            };
            app.UpdaterClient = fakeUpdater;
            app.GetCurrentExecutablePath = () => @"C:\Temp\HexSwap.exe";

            await app.CheckForUpdatesAsync(true);
            var updateTask = app.ApplyUpdateAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            // Disconnect while applyingUpdate is active -> blocked!
            client.Disconnected = true;
            await app.engine.Poll();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(exitCalls == 0 && app.engine.AutoExitState == AutoExitStatus.Idle);

            // Cancel update download cleanly
            app.CancelUpdateDownload();
            await updateTask;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            // 3. Reconnect, disconnect with gated countdown -> verify visible countdown UI, then cancel via toggle
            client.Disconnected = false;
            await app.engine.Poll();
            var countdownGate = new TaskCompletionSource<bool>();
            app.engine.DelayAsync = async (ms, ct) => {
                using (ct.Register(() => countdownGate.TrySetCanceled()))
                    await countdownGate.Task;
                now += ms;
            };
            client.Disconnected = true;
            await app.engine.Poll();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.engine.AutoExitState == AutoExitStatus.CountingDown &&
                reason.Text.Contains("游戏已退出") && reason.Text.Contains("3 秒后自动退出") &&
                conn.Text == "即将退出" && exitCalls == 0);

            // Cancel countdown by toggling AutoExit OFF
            autoExit.IsChecked = false;
            countdownGate.TrySetResult(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.engine.AutoExitState == AutoExitStatus.Idle && exitCalls == 0);

            // 4. Non-updating state: connect -> disconnect with AutoExit ON -> triggers RequestAppExit callback once
            autoExit.IsChecked = true;
            client.Disconnected = false;
            await app.engine.Poll();
            app.engine.DelayAsync = (ms, ct) => { now += ms; return Task.FromResult(0); };
            client.Disconnected = true;
            await app.engine.Poll();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(exitCalls == 1 && app.engine.AutoExitState == AutoExitStatus.Triggered);

            Console.WriteLine("PASS AutoExit UI: 3-switch echo (0 truncation in 466x528 & 390x378), MoreMenu bounds, applyingUpdate guard, countdown UI & exit callback");
        }
        finally
        {
            w.Close();
            if (File.Exists(tempSettings)) File.Delete(tempSettings);
        }
    }

    static void RaiseMouseDown(UIElement target)
    {
        target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = UIElement.PreviewMouseDownEvent
        });
    }

    static void RaiseKeyDown(UIElement target, Key key)
    {
        var source = PresentationSource.FromVisual(target);
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent
        });
    }

    static Border TemplateBorder(Control control, string partName)
    {
        control.ApplyTemplate();
        control.UpdateLayout();
        return control.Template != null ? control.Template.FindName(partName, control) as Border : null;
    }

    static async Task TestFocusVisibleAndTitleBar()
    {
        // 1. Key classification unit coverage
        Check(FocusCue.IsKeyboardNavigationKey(Key.Tab, ModifierKeys.None, false));
        Check(FocusCue.IsKeyboardNavigationKey(Key.Tab, ModifierKeys.None, true));
        Check(FocusCue.IsKeyboardNavigationKey(Key.Down, ModifierKeys.None, false));
        Check(!FocusCue.IsKeyboardNavigationKey(Key.Down, ModifierKeys.None, true));
        Check(FocusCue.IsKeyboardNavigationKey(Key.Space, ModifierKeys.None, false));
        Check(FocusCue.IsKeyboardNavigationKey(Key.Enter, ModifierKeys.None, false));
        Check(!FocusCue.IsKeyboardNavigationKey(Key.Enter, ModifierKeys.None, true));
        Check(FocusCue.IsKeyboardNavigationKey(Key.F1, ModifierKeys.None, false));
        Check(FocusCue.IsKeyboardNavigationKey(Key.W, ModifierKeys.Control, false));
        Check(FocusCue.IsKeyboardNavigationKey(Key.F, ModifierKeys.Alt, false));
        foreach (var ignoredKey in new[] {
            Key.LeftShift, Key.RightShift, Key.LeftCtrl, Key.RightCtrl,
            Key.LeftAlt, Key.RightAlt, Key.LWin, Key.RWin, Key.Escape, Key.None, Key.A })
        {
            Check(!FocusCue.IsKeyboardNavigationKey(ignoredKey, ModifierKeys.None, false));
        }

        var client = new Preview { Session = new Flow { phase = "None", gameData = new GameData() } };
        var app = new App(true, client);
        var w = app.window;
        w.ShowActivated = true;
        w.ShowInTaskbar = false;
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Left = -9000;
        w.Top = -9000;
        try
        {
            var loaded = new TaskCompletionSource<bool>();
            w.Loaded += delegate { loaded.TrySetResult(true); };
            w.Show();
            await loaded.Task;
            w.Activate();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var mint = (Brush)w.Resources["Mint"];
            var logFocusBg = (Brush)w.Resources["LogFocusBg"];
            var titleBar = (Grid)w.FindName("TitleBar");
            var moreBtn = (Button)w.FindName("MoreBtn");
            var pinBtn = (ToggleButton)w.FindName("Pin");
            var minBtn = (Button)w.FindName("Minimize");
            var exitBtn = (Button)w.FindName("Exit");
            var createBtn = (Button)w.FindName("CreateLobby");
            var wishBtn = (Button)w.FindName("WishlistBtn");
            var delayBtn = (Button)w.FindName("DelayBtn");
            var autoStatusBtn = (Button)w.FindName("AutoStatusBtn");
            var delaySwap = (CheckBox)w.FindName("DelaySwap");
            var delayMin = (TextBox)w.FindName("DelayMin");
            var delayPreset0 = (Button)w.FindName("DelayPreset0");
            var delayPresetFast = (Button)w.FindName("DelayPresetFast");
            var delayPresetDefault = (Button)w.FindName("DelayPresetDefault");
            var benchGrid = (UniformGrid)w.FindName("Bench");

            // 2. Title bar icon button geometry (regular 466x528 & compact 390x378)
            w.UpdateLayout();
            foreach (ButtonBase tb in new ButtonBase[] { moreBtn, pinBtn, minBtn, exitBtn })
            {
                Check(tb.ActualWidth == 34 && tb.ActualHeight == 32);
                var pill = TemplateBorder(tb, "B");
                Check(pill != null && pill.ActualWidth == 30 && pill.ActualHeight == 28 && pill.CornerRadius.TopLeft == 6);
                var topY = pill.TranslatePoint(new Point(0, 0), titleBar).Y;
                var botY = pill.TranslatePoint(new Point(0, pill.ActualHeight), titleBar).Y;
                Check(topY >= 6 && titleBar.ActualHeight - botY >= 6);
            }
            Check(exitBtn.Style == w.Resources["TitleBarCloseAction"]);

            app.FitWorkArea(new Size(390, 378));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            w.UpdateLayout();
            foreach (ButtonBase tb in new ButtonBase[] { moreBtn, pinBtn, minBtn, exitBtn })
            {
                Check(tb.ActualWidth == 32 && tb.ActualHeight == 30);
                var pill = TemplateBorder(tb, "B");
                Check(pill != null && pill.ActualWidth == 28 && pill.ActualHeight == 26);
                var topY = pill.TranslatePoint(new Point(0, 0), titleBar).Y;
                var botY = pill.TranslatePoint(new Point(0, pill.ActualHeight), titleBar).Y;
                Check(topY >= 5 && titleBar.ActualHeight - botY >= 5);
            }
            app.FitWorkArea(new Size(1024, 768));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            // Enable CreateLobby for testing PrimaryAction
            await app.engine.Poll();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(createBtn.IsEnabled);

            // 3. Mouse clicks must NEVER leave ShowFocusVisual=true or Mint focus border
            Check(!FocusCue.GetShowFocusVisual(w) && !FocusCue.GetShowFocusVisual(minBtn));
            RaiseMouseDown(minBtn);
            minBtn.Focus();
            Keyboard.Focus(minBtn);
            w.UpdateLayout();
            Check(!FocusCue.GetShowFocusVisual(w) && !FocusCue.GetShowFocusVisual(minBtn));
            Check(TemplateBorder(minBtn, "B").BorderBrush != mint);

            RaiseMouseDown(wishBtn);
            wishBtn.Focus();
            Keyboard.Focus(wishBtn);
            w.UpdateLayout();
            Check(!FocusCue.GetShowFocusVisual(wishBtn));
            Check(TemplateBorder(wishBtn, "B").BorderBrush != mint);

            RaiseMouseDown(createBtn);
            createBtn.Focus();
            Keyboard.Focus(createBtn);
            w.UpdateLayout();
            Check(!FocusCue.GetShowFocusVisual(createBtn));
            Check(TemplateBorder(createBtn, "Focus").BorderBrush != mint);

            RaiseMouseDown(delayBtn);
            delayBtn.Focus();
            Keyboard.Focus(delayBtn);
            w.UpdateLayout();
            Check(!FocusCue.GetShowFocusVisual(delayBtn));
            Check(TemplateBorder(delayBtn, "B").BorderBrush != mint);

            // Open DelayPopoverLayer to test DelaySwap, presets & DelayMin focus-visible rules
            app.SetDelayPopoverOpen(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            RaiseMouseDown(delaySwap);
            delaySwap.Focus();
            Keyboard.Focus(delaySwap);
            w.UpdateLayout();
            Check(!FocusCue.GetShowFocusVisual(delaySwap));
            Check(TemplateBorder(delaySwap, "Focus").BorderBrush != mint);

            foreach (Button preset in new[] { delayPreset0, delayPresetFast, delayPresetDefault })
            {
                RaiseMouseDown(preset);
                preset.Focus();
                Keyboard.Focus(preset);
                w.UpdateLayout();
                Check(!FocusCue.GetShowFocusVisual(preset));
                Check(TemplateBorder(preset, "B").BorderBrush != mint);
            }

            // Pure modifier keys must not turn ShowFocusVisual on
            RaiseKeyDown(w, Key.LeftShift);
            RaiseKeyDown(w, Key.LeftCtrl);
            RaiseKeyDown(w, Key.LeftAlt);
            Check(!FocusCue.GetShowFocusVisual(w));

            // 4. TextBox exception: DelayMin keeps Mint input border even on mouse click (ShowFocusVisual == false)
            RaiseMouseDown(delayMin);
            delayMin.Focus();
            Keyboard.Focus(delayMin);
            w.UpdateLayout();
            Check(!FocusCue.GetShowFocusVisual(w));
            if (delayMin.IsKeyboardFocused)
                Check(TemplateBorder(delayMin, "Frame").BorderBrush == mint);

            // 5. Keyboard navigation (Tab) enables ShowFocusVisual across all MainWindow controls
            RaiseKeyDown(w, Key.Tab);
            Check(FocusCue.GetShowFocusVisual(w) && FocusCue.GetShowFocusVisual(minBtn) &&
                FocusCue.GetShowFocusVisual(delaySwap) && FocusCue.GetShowFocusVisual(createBtn));

            Action<Control, string> checkKeyboardFocusVisible = (ctrl, part) => {
                ctrl.Focus();
                Keyboard.Focus(ctrl);
                w.UpdateLayout();
                if (ctrl.IsKeyboardFocused)
                    Check(TemplateBorder(ctrl, part).BorderBrush == mint);
            };
            checkKeyboardFocusVisible(delaySwap, "Focus");
            checkKeyboardFocusVisible(delayPreset0, "B");
            checkKeyboardFocusVisible(delayPresetFast, "B");
            checkKeyboardFocusVisible(delayPresetDefault, "B");
            app.SetDelayPopoverOpen(false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            RaiseKeyDown(w, Key.Tab);

            checkKeyboardFocusVisible(minBtn, "B");
            checkKeyboardFocusVisible(pinBtn, "B");
            checkKeyboardFocusVisible(moreBtn, "B");
            checkKeyboardFocusVisible(exitBtn, "B");
            checkKeyboardFocusVisible(wishBtn, "B");
            checkKeyboardFocusVisible(delayBtn, "B");
            checkKeyboardFocusVisible(autoStatusBtn, "B");
            checkKeyboardFocusVisible(createBtn, "Focus");

            // Check LogText & bench hero button under keyboard focus
            var logs = (StackPanel)w.FindName("Logs");
            var topLog = (TextBlock)((Grid)logs.Children[0]).Children[1];
            topLog.Focus();
            Keyboard.Focus(topLog);
            w.UpdateLayout();
            if (topLog.IsKeyboardFocused)
                Check(topLog.Background == logFocusBg);

            client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue } } };
            client.Heroes = new[] { 103, 81, 222 };
            app.engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow, Flow = client.Session });
            await app.engine.Poll();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var benchHero = (Button)benchGrid.Children[0];
            checkKeyboardFocusVisible(benchHero, "B");

            // Mouse down immediately hides focus ring on currently focused control
            RaiseMouseDown(benchHero);
            w.UpdateLayout();
            Check(!FocusCue.GetShowFocusVisual(w) && !FocusCue.GetShowFocusVisual(benchHero));
            Check(TemplateBorder(benchHero, "B").BorderBrush != mint);

            // 6. Minimize click anti-residue: clicking Minimize with mouse clears focus & stays clean after restore
            RaiseMouseDown(minBtn);
            minBtn.Focus();
            Keyboard.Focus(minBtn);
            minBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!FocusCue.GetShowFocusVisual(w) && FocusManager.GetFocusedElement(w) != minBtn);
            w.WindowState = WindowState.Normal;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            w.UpdateLayout();
            Check(!FocusCue.GetShowFocusVisual(w) && FocusManager.GetFocusedElement(w) != minBtn &&
                TemplateBorder(minBtn, "B").BorderBrush != mint);

            // 7. WishlistWindow :focus-visible & SearchBox exception
            app.options.Wishlist = new[] { 81, 222 };
            RaiseMouseDown(wishBtn);
            var panel = app.OpenWishlistWindow();
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                panel.Activate();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(!FocusCue.GetShowFocusVisual(panel));
                Check(panel.CloseButton.Style == panel.Resources["TitleBarCloseAction"]);

                // SearchBox retains Mint active border on mouse focus even when ShowFocusVisual == false
                RaiseMouseDown(panel.SearchBox);
                panel.SearchBox.Focus();
                Keyboard.Focus(panel.SearchBox);
                panel.UpdateLayout();
                Check(!FocusCue.GetShowFocusVisual(panel));
                if (panel.SearchBox.IsKeyboardFocusWithin)
                    Check(panel.SearchFrame.BorderBrush == mint);

                // Mouse click on Browse / AutoToggle / Close / ClearAll shows NO Mint focus ring
                foreach (Control c in new Control[] { panel.BrowseButton, panel.CloseButton, panel.ClearAllButton })
                {
                    RaiseMouseDown(c);
                    c.Focus();
                    Keyboard.Focus(c);
                    panel.UpdateLayout();
                    Check(!FocusCue.GetShowFocusVisual(c) && TemplateBorder(c, "B").BorderBrush != mint);
                }
                RaiseMouseDown(panel.AutoToggle);
                panel.AutoToggle.Focus();
                Keyboard.Focus(panel.AutoToggle);
                panel.UpdateLayout();
                Check(!FocusCue.GetShowFocusVisual(panel.AutoToggle) && TemplateBorder(panel.AutoToggle, "Focus").BorderBrush != mint);

                // Tab enables focus ring on WishlistWindow buttons & switch
                RaiseKeyDown(panel, Key.Tab);
                Check(FocusCue.GetShowFocusVisual(panel) && FocusCue.GetShowFocusVisual(panel.BrowseButton));
                panel.BrowseButton.Focus();
                Keyboard.Focus(panel.BrowseButton);
                panel.UpdateLayout();
                if (panel.BrowseButton.IsKeyboardFocused)
                    Check(TemplateBorder(panel.BrowseButton, "B").BorderBrush == mint);

                panel.AutoToggle.Focus();
                Keyboard.Focus(panel.AutoToggle);
                panel.UpdateLayout();
                if (panel.AutoToggle.IsKeyboardFocused)
                    Check(TemplateBorder(panel.AutoToggle, "Focus").BorderBrush == mint);

                // Mouse click hides it immediately
                RaiseMouseDown(panel.AutoToggle);
                panel.UpdateLayout();
                Check(!FocusCue.GetShowFocusVisual(panel) && TemplateBorder(panel.AutoToggle, "Focus").BorderBrush != mint);
            }
            finally
            {
                panel.Close();
                app.options.Wishlist = new int[0];
            }
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            // 8. HelpWindow :focus-visible (mouse-opened starts clean; F1/Tab shows focus ring)
            RaiseMouseDown(moreBtn);
            var help = app.OpenHelpWindow();
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                help.Activate();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(!FocusCue.GetShowFocusVisual(help));
                Check(help.CloseTitleButton.Style == help.Resources["TitleBarCloseAction"]);
                // CloseFooterButton is focused on Loaded, but must NOT show Mint focus ring when opened by mouse
                Check(TemplateBorder(help.CloseFooterButton, "B").BorderBrush != mint);

                RaiseKeyDown(help, Key.Tab);
                Check(FocusCue.GetShowFocusVisual(help));
                help.CloseFooterButton.Focus();
                Keyboard.Focus(help.CloseFooterButton);
                help.UpdateLayout();
                if (help.CloseFooterButton.IsKeyboardFocused)
                    Check(TemplateBorder(help.CloseFooterButton, "B").BorderBrush == mint);

                help.CloseTitleButton.Focus();
                Keyboard.Focus(help.CloseTitleButton);
                help.UpdateLayout();
                if (help.CloseTitleButton.IsKeyboardFocused)
                    Check(TemplateBorder(help.CloseTitleButton, "B").BorderBrush == mint);

                RaiseMouseDown(help.CloseTitleButton);
                help.UpdateLayout();
                Check(!FocusCue.GetShowFocusVisual(help) && TemplateBorder(help.CloseTitleButton, "B").BorderBrush != mint);
            }
            finally
            {
                help.Close();
            }
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            // Opening HelpWindow via F1 propagates keyboard focus modality
            w.Activate();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            RaiseKeyDown(w, Key.F1);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.HelpPanel != null && FocusCue.GetShowFocusVisual(app.HelpPanel));
            app.HelpPanel.Close();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            Console.WriteLine("PASS :focus-visible & title bar polish: mouse click leaves zero focus ring, Tab shows focus ring across Main/Wishlist/Help, TextBox keeps active border, Minimize restore clean");
        }
        finally
        {
            w.Close();
        }
    }

    static async Task TestDelayCapsuleAndPopover(App app, Preview demo)
    {
        var w = app.window;
        var engine = app.engine;
        var delayBtn = (Button)w.FindName("DelayBtn");
        var delayBtnText = (TextBlock)w.FindName("DelayBtnText");
        var delayBtnDot = (System.Windows.Shapes.Ellipse)w.FindName("DelayBtnDot");
        var delayBackdrop = (Border)w.FindName("DelayBackdrop");
        var delaySwap = (CheckBox)w.FindName("DelaySwap");
        var delayRange = (StackPanel)w.FindName("DelayRange");
        var delayMin = (TextBox)w.FindName("DelayMin");
        var delayMax = (TextBox)w.FindName("DelayMax");
        var p0 = (Button)w.FindName("DelayPreset0");
        var pFast = (Button)w.FindName("DelayPresetFast");
        var pDef = (Button)w.FindName("DelayPresetDefault");
        var benchScroll = (ScrollViewer)w.FindName("BenchScroll");
        var mint = (Brush)w.Resources["Mint"];
        var dim = (Brush)w.Resources["Dim"];
        var ink = (Brush)w.Resources["Ink"];
        var tempSettings = Path.Combine(Path.GetFullPath("output"), "delay-popover-" + Guid.NewGuid().ToString("N") + ".json");
        var origSettings = app.SettingsFile;
        app.SettingsFile = tempSettings;

        try
        {
            // Ensure full 10-hero ChampSelect bench in regular 466x528
            demo.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue } } };
            demo.Heroes = new[] { 103, 81, 222, 99, 157, 22, 64, 51, 202, 412, 55 };
            engine.Error = 0;
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow, Flow = demo.Session });
            await engine.Poll();
            app.FitWorkArea(new Size(1024, 768));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            // Reset to default 120-200 enabled via preset button
            ((IInvokeProvider)new ButtonAutomationPeer(delayBtn)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.IsDelayPopoverOpen);
            ((IInvokeProvider)new ButtonAutomationPeer(pDef)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            // 1. Capsule text & states: range (120–200ms), single (150ms), off (即时换人)
            Check(delayBtnText.Text == "延迟 120–200ms" && delayBtnDot.Fill == mint &&
                AutomationProperties.GetName(delayBtn).Contains("延迟 120–200ms") &&
                delayBtn.ToolTip.ToString().Contains("延迟换人") &&
                pDef.Foreground == mint && pFast.Foreground == ink && p0.Foreground == ink);

            // Regular 466x528 bounds & zero bench scroll while open
            VerifyDelayPopoverBounds(w, "delay-regular-466x528");
            Check(benchScroll.ScrollableHeight == 0);

            // Compact 390x378 bounds while open -> zero clipping
            app.FitWorkArea(new Size(390, 378));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            VerifyDelayPopoverBounds(w, "delay-compact-390x378");
            app.FitWorkArea(new Size(1024, 768));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            // 2. Presets: 20–60, 0ms, 120–200 -> persistence & active highlight
            ((IInvokeProvider)new ButtonAutomationPeer(pFast)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var savedFast = Options.Read(tempSettings);
            Check(app.options.DelaySwap && app.options.DelayMinMs == 20 && app.options.DelayMaxMs == 60 &&
                savedFast.DelaySwap && savedFast.DelayMinMs == 20 && savedFast.DelayMaxMs == 60 &&
                delayMin.Text == "20" && delayMax.Text == "60" &&
                delayBtnText.Text == "延迟 20–60ms" &&
                pFast.Foreground == mint && pDef.Foreground == ink && p0.Foreground == ink);

            ((IInvokeProvider)new ButtonAutomationPeer(p0)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var savedOff = Options.Read(tempSettings);
            Check(!app.options.DelaySwap && !savedOff.DelaySwap &&
                delaySwap.IsChecked == false && !delayRange.IsEnabled &&
                delayBtnText.Text == "即时换人" && delayBtnDot.Fill != mint &&
                AutomationProperties.GetName(delayBtn).Contains("即时换人") &&
                delayBtn.ToolTip.ToString().Contains("即时换人") &&
                p0.Foreground == mint && pFast.Foreground == ink && pDef.Foreground == ink);

            // Clicking 120–200 from OFF re-enables delay, enables inputs, persists
            ((IInvokeProvider)new ButtonAutomationPeer(pDef)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var savedDef = Options.Read(tempSettings);
            Check(app.options.DelaySwap && app.options.DelayMinMs == 120 && app.options.DelayMaxMs == 200 &&
                savedDef.DelaySwap && savedDef.DelayMinMs == 120 && savedDef.DelayMaxMs == 200 &&
                delaySwap.IsChecked == true && delayRange.IsEnabled &&
                delayBtnText.Text == "延迟 120–200ms" &&
                pDef.Foreground == mint && p0.Foreground == ink);

            // Single-value delay (150ms) displays "延迟 150ms" and unhighlights all 3 presets
            delayMin.Text = "150";
            delayMax.Text = "150";
            MoveFocus(delayMax, delaySwap);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(delayBtnText.Text == "延迟 150ms" && delayBtnDot.Fill == mint &&
                p0.Foreground == ink && pFast.Foreground == ink && pDef.Foreground == ink);

            // 3. Closing via backdrop commits valid uncommitted edits first
            delayMin.Text = "80";
            delayMax.Text = "140";
            delayBackdrop.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var savedBackdrop = Options.Read(tempSettings);
            Check(!app.IsDelayPopoverOpen && delayBtnText.Text == "延迟 80–140ms" &&
                savedBackdrop.DelayMinMs == 80 && savedBackdrop.DelayMaxMs == 140 &&
                delayBtn.Foreground == ink);

            // 4. Re-clicking DelayBtn opens and closes popover
            ((IInvokeProvider)new ButtonAutomationPeer(delayBtn)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.IsDelayPopoverOpen && delayBtn.Foreground == mint);
            ((IInvokeProvider)new ButtonAutomationPeer(delayBtn)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!app.IsDelayPopoverOpen);

            // 5. Esc handling: dirty input reverts on first Esc, second Esc closes; clean Esc closes immediately
            ((IInvokeProvider)new ButtonAutomationPeer(delayBtn)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            delayMin.Focus();
            Keyboard.Focus(delayMin);
            delayMin.Text = "999";
            if (delayMin.IsKeyboardFocused)
            {
                RaiseKeyDown(w, Key.Escape);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(app.IsDelayPopoverOpen && delayMin.Text == "80" && app.options.DelayMinMs == 80);
            }
            RaiseKeyDown(w, Key.Escape);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!app.IsDelayPopoverOpen);

            // 6. Mutual exclusion with MoreMenuLayer, WishlistWindow, and HelpWindow
            app.SetDelayPopoverOpen(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.IsDelayPopoverOpen && !app.IsMoreMenuOpen);

            app.SetMoreMenuOpen(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.IsMoreMenuOpen && !app.IsDelayPopoverOpen);

            app.SetDelayPopoverOpen(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.IsDelayPopoverOpen && !app.IsMoreMenuOpen);

            var wish = app.OpenWishlistWindow();
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(!app.IsDelayPopoverOpen && wish.IsVisible);
            }
            finally { wish.Close(); }
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            app.SetDelayPopoverOpen(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var help = app.OpenHelpWindow();
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(!app.IsDelayPopoverOpen && help.IsVisible);
            }
            finally { help.Close(); }
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            // Collapsed OFF capsule uses Dim foreground
            app.SetDelayPopoverOpen(true);
            ((IInvokeProvider)new ButtonAutomationPeer(p0)).Invoke();
            app.SetDelayPopoverOpen(false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!app.IsDelayPopoverOpen && delayBtnText.Text == "即时换人" && delayBtn.Foreground == dim);

            // Restore default 120–200 enabled
            app.SetDelayPopoverOpen(true);
            ((IInvokeProvider)new ButtonAutomationPeer(pDef)).Invoke();
            app.SetDelayPopoverOpen(false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            Console.WriteLine("PASS delay capsule & mini popover: 3 states, 3 presets + persistence, backdrop/re-click/Esc close, mutual exclusion & bounds in 466x528 / 390x378");
        }
        finally
        {
            app.SetDelayPopoverOpen(false, false);
            app.SetMoreMenuOpen(false);
            app.SettingsFile = origSettings;
            if (File.Exists(tempSettings)) File.Delete(tempSettings);
        }
    }

    sealed class FloatingDemo : Demo
    {
        public int Requests, Polls;
        public bool Offline, Reject;
        public override Task<Flow> GameFlow()
        {
            Polls++;
            if (Offline) throw new ClientError(-6);
            return base.GameFlow();
        }
        public override Task Swap(int id)
        {
            Requests++;
            if (Reject) throw new ClientError(409);
            return base.Swap(id);
        }
    }

    static async Task TestFloatingWindow()
    {
        var client = new FloatingDemo();
        var app = new App(true, client);
        var main = app.window;
        main.ShowActivated = main.ShowInTaskbar = false;
        long now = 0;
        var deadline = new TaskCompletionSource<bool>();
        int waits = 0;
        app.engine.NowMs = () => now;
        app.engine.DelayAsync = (delay, token) => { waits++; return deadline.Task; };
        try
        {
            main.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var entry = (Button)main.FindName("FloatBtn");
            CheckHit(main, entry);
            ((IInvokeProvider)new ButtonAutomationPeer(entry)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var strip = app.Strip;
            Check(strip.IsVisible && !main.IsVisible && !strip.ShowActivated && !strip.ShowInTaskbar && strip.Topmost);
            var root = (Border)strip.Content;
            var turn = (Button)root.FindName("Direction");
            var expand = (Button)root.FindName("Expand");
            var roster = (StackPanel)root.FindName("Roster");
            var caption = (TextBlock)root.FindName("Caption");
            var s = app.options.Floating;
            Check(caption.Text == "等待客户端" && !s.Vertical);
            Capture(strip, "floating-waiting", 2);
            app.options.Wishlist = new[] { 81, 99 };
            await app.engine.Poll();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(roster.Children.Count == 10 && roster.Orientation == Orientation.Horizontal);
            var first = (Button)roster.Children[0];
            Check(first.Width == 44 && first.Height == 44 && (int)first.Tag == 81 &&
                ToolTipService.GetInitialShowDelay(first) == 300 && AutomationProperties.GetName(first).Contains("#1"));
            CheckHit(strip, first);
            ((IInvokeProvider)new ButtonAutomationPeer(first)).Invoke();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(app.engine.Reserved == 81 && waits == 1);
            var planned = app.engine.ReservedDelayMs;
            Capture(strip, "floating-horizontal", 2);
            Action flip = () => turn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            flip();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(s.Vertical && roster.Orientation == Orientation.Vertical && roster.Children[0] == first);
            CheckHit(strip, expand);
            Capture(strip, "floating-vertical", 2);
            for (int i = 0; i < 24; i++)
            {
                flip();
                if (i % 4 == 0) { app.RestoreMain(); app.StartFloating(); }
                Check(app.Strip == strip && roster.Children[0] == first && app.engine.Reserved == 81 &&
                    app.engine.ReservedDelayMs == planned && client.Requests == 0 && waits == 1 && client.Polls == 1);
            }
            now = 4000;
            deadline.SetResult(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(client.Requests == 1 && app.engine.Current == 81 && !roster.Children.Contains(first));
            Check(strip.Notice.IsOpen && !strip.Notice.IsHitTestVisible && !strip.Notice.Focusable &&
                ((TextBlock)((Border)strip.Notice.Child).Child).Text.Contains("已换到"));
            app.ChangeFloating(() => s.Notices = false);
            Check(!strip.Notice.IsOpen);
            app.ChangeFloating(() => s.Notices = true);
            first.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(client.Requests == 1);
            now += 5000;
            app.UpdateTimers(true);
            strip.BuildMenu();
            var menu = strip.ContextMenu;
            Func<string, MenuItem> item = name => menu.Items.OfType<MenuItem>().Single(m => m.Header.ToString().StartsWith(name));
            Check(item("头像大小").Items.Count == 5 && item("不透明度").Items.Count == 7);
            menu.PlacementTarget = root;
            menu.Placement = PlacementMode.Right;
            menu.IsOpen = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(menu.IsVisible && item("恢复主窗口").ActualHeight >= 24);
            CaptureElement(menu, "floating-menu");
            item("头像大小").IsSubmenuOpen = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(((MenuItem)item("头像大小").Items[0]).IsVisible);
            item("头像大小").IsSubmenuOpen = false;
            menu.IsOpen = false;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            item("心愿单自动预约").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(app.options.AutoWishlist);
            strip.BuildMenu();
            item("暂停本局").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(app.engine.WishlistPausedForMatch);
            Capture(strip, "floating-paused-vertical", 2);
            flip();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Capture(strip, "floating-paused", 2);
            app.OpenFloatingDelay();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var card = (Border)main.FindName("DelayPopover");
            Check(card.IsVisible && ((TextBox)main.FindName("DelayMin")).IsVisible);
            ((Button)main.FindName("DelayPresetFast")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(app.options.DelayMinMs == 20 && app.options.DelayMaxMs == 60);
            var popup = (Popup)card.Parent;
            popup.IsOpen = false;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(card.Parent == main.FindName("DelayPopoverLayer"));
            var wishes = app.OpenWishlistWindow();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(wishes.IsVisible && wishes.Owner == strip && wishes.ActualHeight > 200);
            wishes.Close();
            s.SelectOnly = true;
            client.Offline = true;
            await app.engine.Poll();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(strip.IsVisible && caption.Text == "正在重连" && app.engine.WishlistPausedForMatch);
            Capture(strip, "floating-reconnect", 2);
            client.Offline = false;
            await app.engine.Poll();
            Check(app.engine.WishlistPausedForMatch);
            app.engine.ResumeWishlistForMatch();
            Check(!app.engine.WishlistPausedForMatch);
            client.Session.phase = "InProgress";
            await app.engine.Poll();
            Check(!strip.IsVisible && !main.IsVisible);
            s.SelectOnly = false;
            client.Offline = true;
            await app.engine.Poll();
            Check(!strip.IsVisible);
            client.Offline = false;
            client.Session.phase = "Lobby";
            await app.engine.Poll();
            Check(strip.IsVisible && caption.Text == "等待选人");
            app.ChangeFloating(() => s.SelectOnly = true);
            Check(!strip.IsVisible);
            client.Session.phase = "ChampSelect";
            await app.engine.Poll();
            foreach (int count in new[] { 0, 1, 2, 5, 10, 12 })
            {
                client.Heroes = new[] { 81,103,222,99,157,22,64,51,202,45,412,1,2 }.Take(count+1).ToArray();
                await app.engine.Poll();
                foreach (int size in FloatingOptions.Sizes)
                {
                    app.ChangeFloating(() => s.Size = size);
                    flip();
                    strip.UpdateLayout();
                    Check(roster.Children.Count == count && roster.Children.Cast<Button>().All(b => b.Width <= size && b.Width >= 32));
                }
                if (count == 0) Check(caption.Text == "暂无候补");
            }
            app.HideToTray();
            await app.engine.Poll();
            Check(!main.IsVisible && !strip.IsVisible);
            app.RestoreMain();
            await app.engine.Poll();
            Check(main.IsVisible && !strip.IsVisible && !s.Enabled);
            app.StartFloating();
            expand.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(main.IsVisible && !strip.IsVisible && client.Requests == 1);
            app.StartFloating();
            client.Reject = true;
            now += 10000;
            app.UpdateTimers(true);
            await app.engine.Swap(222);
            Check(strip.Notice.IsOpen && ((TextBlock)((Border)strip.Notice.Child).Child).Text.Contains("HTTP 409"));
            strip.Close();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!strip.IsVisible && !main.IsVisible);
            app.StartFloating();
        }
        finally { main.Close(); }
        Check(!app.Strip.IsVisible && !Application.Current.Windows.Cast<Window>().Contains(app.Strip));
        var settings = Path.Combine("output", "floating-" + Guid.NewGuid().ToString("N") + ".json");
        new Options { Floating = new FloatingOptions { Enabled = true, Vertical = true, SelectOnly = true } }.Save(settings);
        var restored = new App(true, new Demo(), settings);
        try
        {
            restored.StartFloating();
            Check(!restored.window.IsVisible && !restored.Strip.IsVisible);
            await restored.engine.Poll();
            Check(!restored.window.IsVisible && restored.Strip.IsVisible && restored.options.Floating.Vertical);
        }
        finally { restored.window.Close(); File.Delete(settings); }
        Check(!restored.Strip.IsVisible);
        Console.WriteLine("PASS floating window, shared timer, one swap, orientation, roster, menu, disconnect and tray lifecycle");
    }

    [STAThread]
    static int Main()
    {
        var application=new Application { ShutdownMode=ShutdownMode.OnMainWindowClose };
        var demo=new Preview();
        var app=new App(true,demo);
        var w=app.window;
        w.ShowActivated=false;
        w.ShowInTaskbar=false;
        w.WindowStartupLocation=WindowStartupLocation.Manual;
        w.Left=-9000;
        w.Top=-9000;
        int result=1;
        w.Loaded += async delegate {
            try
            {
                await app.engine.Poll();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Capture(w,"demo");
                var grid=(UniformGrid)w.FindName("Bench");
                Check(grid.Children.Count==10 && app.engine.Current==103);

                // Five allies have picked, but LCU is still in BAN_PICK. Finish via HTTP snapshot.
                var tip=(TextBlock)w.FindName("Tip");
                app.engine.HandleEvent(new ClientEvent { Kind=EventKind.Select, Deleted=true });
                var initial=await new Demo().Select();
                initial.timer.phase="BAN_PICK";
                app.engine.HandleEvent(new ClientEvent { Kind=EventKind.Select, Select=initial });
                Check(tip.Text.Contains("可点击预约"));
                var hero=(Button)grid.Children[0];
                hero.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                string plan="本次 +"+app.engine.ReservedDelayMs+"ms";
                Check(app.engine.Reserved==81 && app.engine.Current==103 && tip.Text.Contains("等初选结束") && tip.Text.Contains(plan));
                initial.timer=null;
                app.engine.HandleEvent(new ClientEvent { Kind=EventKind.Select, Select=initial });
                Check(app.engine.WaitingForInitialPicks && app.engine.Reserved==81);
                Capture(w,"initial-pending");
                var firstWait = System.Diagnostics.Stopwatch.StartNew();
                await app.engine.Poll();
                Check(!tip.Text.Contains("等初选结束") && app.engine.Reserved==81 && tip.Text.Contains(plan));
                Capture(w,"initial-cooling");
                while (app.engine.Current==103 && firstWait.ElapsedMilliseconds<5500) await Task.Delay(10);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(app.engine.Current==81 && firstWait.ElapsedMilliseconds>=3100);
                var logRows=((StackPanel)w.FindName("Logs")).Children;
                var resultText=((TextBlock)((Grid)logRows[0]).Children[1]).Text;
                var planText=((TextBlock)((Grid)logRows[1]).Children[1]).Text;
                Check(resultText.Contains("实际延迟") && !resultText.Contains("发送后") && !resultText.Contains("耗时"));
                Check(planText.Contains("计划延迟") && !planText.Contains("等待"));
                Console.WriteLine("PASS initial cooldown from FINALIZATION plus click delay " + firstWait.ElapsedMilliseconds + "ms");
                Check(tip.Text.Contains("秒后可再次换人") && !grid.Children[1].IsEnabled);
                Capture(w,"swap-wait");
                while (!grid.Children[1].IsEnabled && firstWait.ElapsedMilliseconds<6000) await Task.Delay(10);
                Check(grid.Children[1].IsEnabled);
                Capture(w,"swapped");

                var delayBtn=(Button)w.FindName("DelayBtn");
                var delayBtnText=(TextBlock)w.FindName("DelayBtnText");
                var delayBox=(CheckBox)w.FindName("DelaySwap");
                var delayRange=(StackPanel)w.FindName("DelayRange");
                var delayMin=(TextBox)w.FindName("DelayMin");
                var delayMax=(TextBox)w.FindName("DelayMax");
                Check(delayBtn!=null && delayBtn.ActualHeight>=24 && delayBtnText.Text=="延迟 120–200ms");
                CheckHit(w, delayBtn);
                CheckInsideWindow(w, delayBtn, "regular-466x528:DelayBtn");
                Check(delayBox!=null && delayBox.IsChecked==true);
                Check(delayRange!=null && delayRange.IsEnabled && delayMin.Text=="120" && delayMax.Text=="200");
                Check(tip.Text.Contains("已就绪立即换") && tip.Text.Contains("+120~200ms"));
                // Open mini delay popover and verify it fits inside window bounds without clipping
                ((IInvokeProvider)new ButtonAutomationPeer(delayBtn)).Invoke();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(app.IsDelayPopoverOpen);
                VerifyDelayPopoverBounds(w, "main-regular-466x528");
                Check((int)w.ActualWidth==466 && (int)w.ActualHeight==528);

                // Disabling DelaySwap disables DelayRange inputs and updates capsule to 即时换人
                ((IToggleProvider)new CheckBoxAutomationPeer(delayBox)).Toggle();
                Check(delayBox.IsChecked==false && !delayRange.IsEnabled && !delayMin.IsEnabled && !delayMax.IsEnabled &&
                    delayBtnText.Text=="即时换人" && tip.Text.Contains("立即模式"));
                ((IToggleProvider)new CheckBoxAutomationPeer(delayBox)).Toggle();
                Check(delayBox.IsChecked==true && delayRange.IsEnabled && delayBtnText.Text=="延迟 120–200ms" && tip.Text.Contains("点击预约"));
                app.SetDelayPopoverOpen(false);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                // Editing DelayMin/DelayMax normalizes, updates Tip, and persists to settings.json
                var tempSettings=Path.Combine(Path.GetFullPath("output"),"settings-"+Guid.NewGuid().ToString("N")+".json");
                app.SettingsFile=tempSettings;
                try
                {
                    var moreMenu = (Border)w.FindName("MoreMenu");
                    var summaryGrid = (Grid)w.FindName("Summary");
                    var autoAccept=(CheckBox)w.FindName("AutoAccept");
                    var autoReturn=(CheckBox)w.FindName("AutoReturn");
                    var autoStatusBtn=(Button)w.FindName("AutoStatusBtn");
                    var autoStatusText=(TextBlock)w.FindName("AutoStatusText");
                    Check(!((Button)w.FindName("CreateLobby")).IsEnabled && app.engine.Phase=="ChampSelect");
                    Check(!summaryGrid.IsAncestorOf(autoAccept) && !summaryGrid.IsAncestorOf(autoReturn));
                    Check(autoAccept.IsChecked==true && autoReturn.IsChecked==false &&
                        w.FindName("Mayhem")==null && w.FindName("Aram")==null);

                    // State 1 (default): AutoAccept ON, AutoReturn OFF -> quiet status echo visible & opens MoreMenu on click
                    Check(autoStatusBtn.Visibility == Visibility.Visible && autoStatusBtn.ActualHeight >= 24 &&
                        autoStatusText.Text == "已开：自动接受" && !app.IsMoreMenuOpen);
                    CheckHit(w, autoStatusBtn);
                    ((IInvokeProvider)new ButtonAutomationPeer(autoStatusBtn)).Invoke();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Check(app.IsMoreMenuOpen);
                    VerifyMoreMenuBounds(w, "regular-from-status");
                    Check(moreMenu.IsAncestorOf(autoAccept) && moreMenu.IsAncestorOf(autoReturn));

                    var acceptToggle=(IToggleProvider)new CheckBoxAutomationPeer(autoAccept);
                    var returnToggle=(IToggleProvider)new CheckBoxAutomationPeer(autoReturn);

                    // State 2: both OFF -> status echo collapsed
                    acceptToggle.Toggle();
                    Check(!app.options.AutoAccept && !Options.Read(tempSettings).AutoAccept &&
                        autoStatusBtn.Visibility == Visibility.Collapsed && autoStatusText.Text == "");

                    // State 3: AutoAccept OFF, AutoReturn ON -> "已开：自动回房"
                    returnToggle.Toggle();
                    Check(app.options.AutoReturn && Options.Read(tempSettings).AutoReturn && !app.options.AutoAccept &&
                        autoStatusBtn.Visibility == Visibility.Visible && autoStatusText.Text == "已开：自动回房");

                    // State 4: both ON -> "已开：自动接受 · 自动回房"
                    acceptToggle.Toggle();
                    Check(app.options.AutoAccept && Options.Read(tempSettings).AutoAccept && app.options.AutoReturn &&
                        autoStatusBtn.Visibility == Visibility.Visible && autoStatusText.Text == "已开：自动接受 · 自动回房");

                    // Restore default (AutoAccept ON, AutoReturn OFF) and close popover
                    returnToggle.Toggle();
                    Check(!app.options.AutoReturn && !Options.Read(tempSettings).AutoReturn &&
                        autoStatusBtn.Visibility == Visibility.Visible && autoStatusText.Text == "已开：自动接受");
                    app.SetMoreMenuOpen(false);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Check(!app.IsMoreMenuOpen);
                    Console.WriteLine("PASS settings popover automation toggles, 4-state status echo, click-to-open & persistence");

                    app.SetDelayPopoverOpen(true);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    delayMin.Text="350";
                    MoveFocus(delayMin,delayMax);
                    Check(delayMin.Text=="350" && delayMax.Text=="200");
                    delayMax.Text="500";
                    MoveFocus(delayMax,delayBox);
                    Check(Options.Read(tempSettings).DelayMinMs==350 && Options.Read(tempSettings).DelayMaxMs==500 &&
                        delayBtnText.Text=="延迟 350–500ms");
                    Capture(w,"range-saved");
                    Console.WriteLine("PASS editing minimum then maximum saves 350-500 together");
                    delayMax.Text="150";
                    MoveFocus(delayMax,delayBox);
                    Check(delayMin.Text=="150" && delayMax.Text=="350" &&
                        app.options.DelayMinMs==150 && app.options.DelayMaxMs==350 &&
                        delayBtnText.Text=="延迟 150–350ms" && tip.Text.Contains("+150~350ms"));
                    var persisted=Options.Read(tempSettings);
                    Check(persisted.DelayMinMs==150 && persisted.DelayMaxMs==350);

                    delayMin.Text="180";
                    delayMax.Text="180";
                    MoveFocus(delayMax,delayBox);
                    Check(delayBtnText.Text=="延迟 180ms" && tip.Text.Contains("+180ms") && Options.Read(tempSettings).DelayMinMs==180);
                    app.SetDelayPopoverOpen(false);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                }
                finally
                {
                    app.SettingsFile=null;
                    if (File.Exists(tempSettings)) File.Delete(tempSettings);
                }

                // New hero 55 arrives on bench -> enters 3000ms cooldown -> clicking reserves & highlights in UI
                long fakeNow=Math.Max(5000, app.engine.NowMs()+5000);
                app.engine.NowMs=() => fakeNow;
                var reserveGate=new TaskCompletionSource<bool>();
                app.engine.DelayAsync=async (ms,ct) => {
                    using (ct.Register(() => reserveGate.TrySetCanceled()))
                        await reserveGate.Task;
                };
                UpdateBench(app,103,222,99,157,22,64,51,202,45,55);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(app.engine.CooldownRemainingMs(55)==3000);
                var newHeroBtn=(Button)grid.Children[9];
                CheckHit(w, newHeroBtn);
                Check(AutomationProperties.GetName(newHeroBtn).Contains("预约换为") &&
                    AutomationProperties.GetName(newHeroBtn).Contains("3 秒"));
                Check(AutomationProperties.GetName((Button)grid.Children[0]).Contains("立即换为"));
                Capture(w,"mixed-cooldown");
                // A different slot can change between mouse-down and mouse-up.
                UpdateBench(app,103,222,99,157,22,64,51,202,412,55);
                CheckHit(w, newHeroBtn);
                if (grid.Children[9] != newHeroBtn || !newHeroBtn.IsLoaded)
                    throw new Exception("Refreshing a different slot detached the pressed hero");
                newHeroBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(app.engine.Reserved==55 && tip.Text.Contains("已预约") && tip.Text.Contains("本次 +180ms") &&
                    newHeroBtn.ToolTip.ToString().Contains("已预约"));
                Capture(w,"reserved");
                // Clicking reserved hero again cancels reservation
                newHeroBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(app.engine.Reserved==0 && tip.Text.Contains("点击预约"));
                fakeNow+=1000;
                app.UpdateTimers(true);
                Check(AutomationProperties.GetName(newHeroBtn).Contains("2 秒"));
                fakeNow-=1000;
                app.UpdateTimers(true);

                // Use the actual WPF dispatcher and delay timer through to confirmation.
                // 412 is also available in the demo client's backing roster.
                app.engine.DelayAsync = Task.Delay;
                var target=(Button)grid.Children[8];
                CheckHit(w, target);
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                app.engine.NowMs=() => fakeNow + elapsed.ElapsedMilliseconds;
                ((IInvokeProvider)new ButtonAutomationPeer(target)).Invoke();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(app.engine.Reserved==412 && app.engine.Current==81);
                UpdateBench(app,103,222,99,157,22,64,51,202,412);
                Check(grid.Children[8]==target && app.engine.Reserved==412);
                while (app.engine.Current==81 && elapsed.ElapsedMilliseconds<5500) await Task.Delay(25);
                Check(app.engine.Current==412 && app.engine.Reserved==0 && app.engine.Pending==0);
                Check(elapsed.ElapsedMilliseconds >= 3150);
                Console.WriteLine("PASS WPF reservation survived roster updates and completed in " +
                    elapsed.ElapsedMilliseconds + "ms");
                fakeNow += 1000;
                long sent=app.engine.NowMs();
                app.engine.NowMs=()=>sent;
                var readyHero=grid.Children.OfType<Button>().Single(button => (int)button.Tag==81);
                app.UpdateTimers(true);
                CheckHit(w,readyHero);
                readyHero.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Check(app.engine.Current==81 && app.engine.Reserved==0 && app.engine.Pending==0);
                Check(((TextBlock)((Grid)logRows[0]).Children[1]).Text=="已换到伊泽瑞尔");
                Console.WriteLine("PASS WPF ready hero click bypasses configured reservation delay");
                await TestSwapWait(app,grid,sent);

                var pin=(ToggleButton)w.FindName("Pin");
                var pinToggle=(IToggleProvider)new ToggleButtonAutomationPeer(pin);
                Check(w.Topmost && pinToggle.ToggleState==ToggleState.On);
                Check(((RotateTransform)w.FindName("PinAngle")).Angle==0);
                Capture(w,"after");
                pinToggle.Toggle();
                Check(!w.Topmost && pinToggle.ToggleState==ToggleState.Off);
                Check(((RotateTransform)w.FindName("PinAngle")).Angle==35);
                pinToggle.Toggle();
                Check(w.Topmost && pinToggle.ToggleState==ToggleState.On);
                Console.WriteLine("PASS pin defaults on, exposes TogglePattern and changes angle");
                await TestCompactWindow(app,grid);
                await TestMissTiming(app);
                await TestReservationEdit(app);
                await TestUpdates(app,grid);
                TestSingleInstanceMutex();
                TestDelayInputSanitization(app);
                await TestMatchStatus(app,demo);
                await TestWishlistUiAndFlow(app,demo);
                await TestPollingFallbackIndicator(app);
                await TestUpdaterUiAndFlows(app);
                await TestHelpWindowAndA11y(app);
                await TestDelayCapsuleAndPopover(app, demo);
                await TestCursorConsistency(app, demo);
                await TestAutoExitUiAndFlows();
                await TestFocusVisibleAndTitleBar();
                TestSmartTopmost(app,demo);
                await TestWindowPositionMemory();
                await TestFloatingWindow();
                app.engine.Error=-3;
                app.engine.Bench=new int[0];
                app.engine.Current=0;
                app.engine.Changed();
                ((TextBlock)w.FindName("Connection")).Text="未连接";
                Check(!((Button)w.FindName("CreateLobby")).IsEnabled);
                Capture(w,"offline");
                Check(grid.Children.Count==0 && ((TextBlock)w.FindName("Current")).Text=="等待连接");
                await TestLaunchButton(app);
                Console.WriteLine("PASS WPF window, DelaySwap switch, reservation UI, bench, swap, switches, pin, disconnected state");
                result=0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.ToString()); }
            finally { w.Close(); }
        };
        application.Run(w);
        return result;
    }
}
