using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using AndroidX.Media3.Common;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Source;
using AndroidX.Media3.UI;
using Java.Interop;
using Microsoft.Extensions.Logging;
using TabloFireTv.Updates;
using AWebView = Android.Webkit.WebView;
using AProgressBar = Android.Widget.ProgressBar;
using AView = Android.Views.View;
using Log = Android.Util.Log;
using Android.Runtime;

namespace TabloFireTv;

/// <summary>
/// The whole app on screen: the web interface in a WebView, and a native Media3 ExoPlayer on top
/// of it whenever something plays.
///
/// The interface navigates itself with the remote (wwwroot/nav.js moves DOM focus). Native code
/// is left with the jobs that need it: pumping key repeats the Fire TV remote does not send
/// reliably, playing video (the Tablo streams MPEG-2 video with AC3 audio, which the Fire TV
/// decodes in hardware but no WebView can play), and the remote's live-TV controls.
/// </summary>
// Not MainLauncher=true: that only tags the phone launcher category, and this activity needs the
// Leanback one too so Fire TV puts a tile for it on the home screen.
[Activity(
    Theme = "@style/Maui.SplashTheme",
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation |
                           ConfigChanges.UiMode | ConfigChanges.ScreenLayout |
                           ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
[IntentFilter(new[] { Intent.ActionMain },
    Categories = new[] { Intent.CategoryLauncher, "android.intent.category.LEANBACK_LAUNCHER" })]
public class MainActivity : MauiAppCompatActivity
{
    // The app's back end (Server/LocalServer.cs): the web interface and its /api, answered
    // in-process by talking straight to the Tablo. One per process, surviving activity restarts.
    private static LocalServer? _server;
    private static LocalServer Server => _server!;
    private static string HomeUrl => Server.BaseUrl;

    /// <summary>
    /// Injected into the page. When app.js asks the server to play something, the answer's URL is
    /// handed to the native player instead of the page's own &lt;video&gt;, and the page is kept
    /// from trying to play it too. app.js itself is unchanged from tablo-web.
    /// </summary>
    private const string PageScript = @"(function(){
        if (window.__tvPlayIntercept) return;
        window.__tvPlayIntercept = true;

        var video = document.getElementById('video');
        var player = document.getElementById('player');
        if (video) {
            // app.js still assigns video.src; make that a no-op while the native player has it.
            var nativeSrc = Object.getOwnPropertyDescriptor(HTMLMediaElement.prototype, 'src');
            Object.defineProperty(video, 'src', {
                configurable: true,
                get: function(){ return nativeSrc.get.call(this); },
                set: function(v){ if (!window.__tvNativeTakeover) nativeSrc.set.call(this, v); }
            });
        }

        // app.js prefers hls.js for playlists; while native playback has the stream, say it is
        // unsupported so app.js falls through to the (disabled) src assignment above.
        function hookHls(){
            if (!window.Hls || window.Hls.__tvHooked) return;
            var real = window.Hls.isSupported;
            window.Hls.isSupported = function(){
                return window.__tvNativeTakeover ? false : real.apply(this, arguments);
            };
            window.Hls.__tvHooked = true;
        }
        hookHls();
        var hlsTries = 0;
        var hlsTimer = setInterval(function(){
            hookHls();
            if ((window.Hls && window.Hls.__tvHooked) || ++hlsTries > 40) clearInterval(hlsTimer);
        }, 250);

        // Tell native code whether the player panel or a details sheet is open, so Back closes it
        // rather than leaving the app.
        var sheet = document.getElementById('sheet');
        if (window.AndroidTV) {
            var report = function(){
                window.AndroidTV.playerModalState((player && !player.hidden) || (sheet && !sheet.hidden));
            };
            [player, sheet].forEach(function(el){
                if (el) new MutationObserver(report).observe(el, { attributes: true, attributeFilter: ['hidden'] });
            });
        }

        var origFetch = window.fetch;
        window.fetch = function(input, init){
            var url = typeof input === 'string' ? input : (input && input.url) || '';
            var isMosaic = init && init.method === 'POST' && /\/api\/mosaic$/.test(url);
            if (isMosaic) {
                return origFetch.apply(this, arguments).then(function(res){
                    return res.clone().json().then(function(body){
                        if (body.url && body.id && window.AndroidTV) {
                            window.__tvNativeTakeover = true;
                            window.AndroidTV.playMosaic(body.url, body.id, JSON.stringify(body.channels || []), body.layout || '');
                            // The native player owns the sound; stop the page's own auto-cycle,
                            // which app.js starts right after this resolves.
                            [0, 500, 1500].forEach(function(ms){
                                setTimeout(function(){ if (typeof stopRotate === 'function') stopRotate(); }, ms);
                            });
                        }
                        return res;
                    }).catch(function(){ return res; });
                });
            }
            if (!(init && init.method === 'POST' && url.indexOf('/api/play') !== -1)) {
                return origFetch.apply(this, arguments);
            }
            var position = 0, path = '';
            try {
                var req = JSON.parse(init.body);
                position = req.position || 0;
                path = req.path || '';
            } catch (e) {}

            // Resolve only once the takeover flag is set: app.js chains its own attach() onto
            // this promise, and attach() must already see it.
            return origFetch.apply(this, arguments).then(function(res){
                return res.clone().json().then(function(body){
                    if (body.url) {
                        window.__tvNativeTakeover = true;
                        var abs = new URL(body.url, location.href).href;
                        var title = (document.getElementById('playerTitle') || {}).textContent || '';
                        var subtitle = (document.getElementById('playerSub') || {}).textContent || '';
                        if (window.AndroidTV) window.AndroidTV.playNative(abs, title, subtitle, position, !!body.live, path);
                    } else {
                        window.__tvNativeTakeover = false;
                    }
                    return res;
                }).catch(function(){ return res; });
            });
        };
    })();";

    private const string Tag = "TabloFireTv";

    // Without a User-Agent the Tablo answers 403, and the video is fetched from it directly.
    private const string TabloUserAgent = "Tablo-FAST/1.7.0 (Mobile; iPhone; iOS 18.4)";

    // How long a channel press waits for another before tuning: flicking through five channels
    // should tune once, not five times, each holding a tuner until the Tablo notices it is idle.
    private const int ChannelSettleMs = 700;

    // How far behind the live edge live playback sits. The Tablo declares a 1s target duration
    // for ~2s segments, so ExoPlayer's default (three target durations) rebuffers on any hiccup.
    private const long LiveOffsetMs = 6000;

    private AWebView _webView = null!;
    private FrameLayout _root = null!;
    private float _density;

    private bool _playerModalOpen;
    private bool _nativePlayerActive;
    private bool _nativeLive;
    private int _nativeErrorRetries;

    // Channel up/down: the Tablo path playing now, where Up/Down has moved to but not tuned yet,
    // what is being tuned right now, and a generation counter so only the last press tunes.
    private string _nativePath = "";
    private string? _targetPath;
    private string? _tuningPath;
    private int _tuneGeneration;
    private List<NowDto>? _lineup;
    private DateTime _lineupFetchedUtc;
    private int _lineupRefreshing;
    // Every programme seen airing on the channel being watched since it was tuned, so a pause
    // names what is on screen - the next episode once it starts, the earlier one after a rewind.
    private readonly List<AiringDto> _nativeAirings = [];

    // Multi-view (a tablo-web server's combined stream): its session id, the panes' names, and
    // which pane has the sound. Null id when not in multi-view.
    private string? _mosaicId;
    private List<string> _mosaicLabels = [];
    private int _mosaicPane;
    // The server can enlarge a pane ("spotlight"), and moves it around commercials: whether it can,
    // whether one is enlarged now, the last move carried out, and a count of presses so that a move
    // decided before a press is dropped.
    private bool _mosaicSpotlight;
    private bool _mosaicFocus;
    private int _mosaicMoveSeq;
    private int _mosaicPresses;

    private IExoPlayer? _player;

    /// <summary>
    /// ExoPlayer's default buffer, capped by size. The default lets a video stream buffer up to
    /// 50s / ~128 MB of Java byte arrays, and a 2nd-gen Stick gives an app a 192 MB heap, shared
    /// with the WebView. The Tablo's raw MPEG-2 is ~15-19 Mbps, so a paused channel or a
    /// recording could fill most of it. 40 MB is still ~17s of the heaviest channel.
    /// </summary>
    private static ILoadControl CappedLoadControl() =>
        new DefaultLoadControl.Builder()
            .SetTargetBufferBytes(40 * 1024 * 1024)!
            .SetPrioritizeTimeOverSizeThresholds(false)!
            .Build()!;
    private PlayerView? _playerView;
    private FrameLayout? _nativeOverlay;
    private TextView? _overlayTitle;
    // Under the title, only while Menu's info is up on live TV: the description.
    private TextView? _overlayInfo;
    private LinearLayout? _overlayPanel;
    // The airing the title currently describes, so Menu describes the right show.
    private AiringDto? _shownAiring;
    private TextView? _overlayTime;
    private AProgressBar? _overlayProgress;
    private LinearLayout? _overlayBottom;
    // The bottom bar shows on start, on a seek and on pause/play, then hides itself. A paused
    // recording holds its bar. Bumped to cancel a pending hide.
    private int _barGeneration;
    private const int BarHideMs = 4000;
    private readonly Handler _overlayHandler = new(Looper.MainLooper!);

    private readonly Handler _repeatHandler = new(Looper.MainLooper!);
    private Keycode? _heldKey;
    private int _holdTicks;

    private static bool IsCenterKey(Keycode key) =>
        key is Keycode.DpadCenter or Keycode.Enter or Keycode.NumpadEnter;

    private static bool IsDirectional(Keycode key) =>
        key is Keycode.DpadUp or Keycode.DpadDown or Keycode.DpadLeft or Keycode.DpadRight;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        if (_server is null)
        {
            _server = new LocalServer(IPlatformApplication.Current!.Services.GetRequiredService<ILoggerFactory>());
            _server.Start();
        }
        // The in-app server only answers requests carrying this cookie: this WebView's, and the
        // native player's (which copies it).
        CookieManager.Instance!.SetCookie(HomeUrl, $"{LocalServer.CookieName}={Server.Secret}; path=/");

        // Add our layer over MAUI's content view rather than replacing it: MAUI attaches its own
        // page to that view after OnCreate returns, and replacing it crashes on start-up.
        HideSystemBars();
        _density = Resources!.DisplayMetrics!.Density;
        _root = new FrameLayout(this);

        _webView = new AWebView(this)
        {
            LayoutParameters = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent)
        };
        ConfigureWebView(_webView);
        _root.AddView(_webView);

        var mauiContent = (ViewGroup)Window!.DecorView.FindViewById(Android.Resource.Id.Content)!;
        mauiContent.AddView(_root, new ViewGroup.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _webView.LoadUrl(HomeUrl);

        _ = CheckForUpdateAsync();
    }

    // ------------------------------------------------------------------------------ updates

    private async Task CheckForUpdateAsync()
    {
        try
        {
            var check = await AppUpdater.CheckAsync();
            if (check.Available) RunOnUiThread(() => ShowUpdateDialog(check));
        }
        catch
        {
            // No network, or GitHub's rate limit: never worth interrupting anything over.
        }
    }

    private void ShowUpdateDialog(UpdateCheck check)
    {
        if (IsFinishing || IsDestroyed) return;

        new AlertDialog.Builder(this)
            .SetTitle("Update available")
            .SetMessage($"Tablo for Fire TV {check.Version} is ready to install."
                + (string.IsNullOrWhiteSpace(check.Notes) ? "" : $"\n\n{check.Notes}"))
            .SetPositiveButton("Install", (_, _) => _ = InstallUpdateAsync(check))
            .SetNegativeButton("Later", (_, _) => { })
            .Show();
    }

    private async Task InstallUpdateAsync(UpdateCheck check)
    {
        var problem = await AppUpdater.DownloadAndInstallAsync(check);
        if (problem is not null)
            RunOnUiThread(() => Toast.MakeText(this, problem, ToastLength.Long)!.Show());
    }

    // ------------------------------------------------------------------------------ web view

    private void ConfigureWebView(AWebView webView)
    {
        var s = webView.Settings!;
        s.JavaScriptEnabled = true;
        s.DomStorageEnabled = true;
        s.MediaPlaybackRequiresUserGesture = false;
        s.LoadWithOverviewMode = true;
        s.UseWideViewPort = true;
        // The interface is served from inside the app; there is nothing to gain from caching it,
        // and a stale copy after an update would be confusing.
        s.CacheMode = CacheModes.NoCache;

        CookieManager.Instance!.SetAcceptCookie(true);

        webView.SetWebViewClient(new PageClient());
        webView.SetWebChromeClient(new ChromeClient(InjectPageScript));
        webView.AddJavascriptInterface(new Bridge(this), "AndroidTV");
    }

    /// <summary>
    /// Injected from every "the page is ready" signal (page finished, progress 100, resume),
    /// because no single one is reliable on every Fire TV. The script guards itself, so running it
    /// twice does nothing.
    /// </summary>
    private void InjectPageScript() => _webView.EvaluateJavascript(PageScript, null);

    protected override void OnResume()
    {
        base.OnResume();
        InjectPageScript();
        // Back from sleep: the page's minute timer stood still the whole time, so its listings
        // are as old as the nap. Native playback re-reads its own title on the next pause.
        if (!_nativePlayerActive)
            _webView.EvaluateJavascript("window.tvResume && window.tvResume();", null);
    }

    protected override void OnPause()
    {
        base.OnPause();
        if (_nativePlayerActive) _player?.Pause();
    }

    protected override void OnDestroy()
    {
        if (_nativePlayerActive) CloseNativePlayer();
        base.OnDestroy();
    }

    // ------------------------------------------------------------------------------ native player

    /// <summary>Called (via the bridge) when app.js starts playing something: takes over the
    /// screen with ExoPlayer. PlayerView's fit mode scales the picture to the screen while keeping
    /// its aspect ratio.</summary>
    private void ShowNativePlayer(string url, string title, string subtitle, double positionSeconds, bool live, string path,
        string? cookieOverride = null)
    {
        CloseNativePlayer();
        _nativeLive = live;
        _nativeErrorRetries = 0;
        _nativePath = path;
        _targetPath = null;
        _nativeAirings.Clear();
        ResetStallWatchdog();

        // ExoPlayer's HTTP stack is separate from the WebView's cookies, so it is handed the in-app
        // server's cookie explicitly: a recording's playlist comes from that server. The video
        // segments come from the Tablo itself, which needs its User-Agent and ignores the cookie.
        var cookie = cookieOverride ?? CookieManager.Instance?.GetCookie(HomeUrl);
        var http = new DefaultHttpDataSource.Factory().SetUserAgent(TabloUserAgent)!;
        if (!string.IsNullOrEmpty(cookie))
            http.SetDefaultRequestProperties(new Dictionary<string, string> { ["Cookie"] = cookie });
        var sources = new DefaultMediaSourceFactory(this).SetDataSourceFactory(http);

        var player = new ExoPlayerBuilder(this)
            .SetMediaSourceFactory(sources)
            .SetLoadControl(CappedLoadControl())
            .Build()!;
        // Inflated from XML because surface_type (a TextureView, which composites reliably over the
        // WebView on Fire TV) has no runtime setter.
        var playerView = (PlayerView)LayoutInflater.From(this)!.Inflate(Resource.Layout.player_view, _root, false)!;
        playerView.LayoutParameters = new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);
        playerView.Player = player;
        playerView.UseController = false;
        playerView.ResizeMode = AspectRatioFrameLayout.ResizeModeFit;

        player.AddListener(new PlayerListener(this));
        player.SetMediaItem(BuildMediaItem(url, live));
        player.Prepare();
        if (!live && positionSeconds > 0) player.SeekTo((long)(positionSeconds * 1000));

        _root.AddView(playerView);
        _playerView = playerView;
        _player = player;
        _nativePlayerActive = true;
        SetKeepScreenOn(true);
        // Hidden, not just covered. A covered WebView still redraws its page on every animation
        // frame - measured on a 2nd-gen Stick at ~50% of a core, two thirds of the app's CPU during
        // live TV, against ~20% for ExoPlayer and the decoder. Its scripts keep running; only the
        // drawing stops.
        _webView.Visibility = ViewStates.Invisible;

        BuildNativeOverlay(title, subtitle);
        // Live has no progress bar; its time line only says how far behind live a pause or rewind
        // has left you.
        if (live && _overlayProgress is { } pb) pb.Visibility = ViewStates.Gone;
        SetNativeTitleVisible(false);
        player.Play();
        SetNativeTitleVisible(false);
        ShowNativeBar();
        _overlayHandler.Post(NativeOverlayTick);

        // Fetch the channel list while the picture is starting, so the first Up or Down press
        // already has one to step through - and note what is on at tune-in, so a rewind back
        // across the next programme boundary still knows its name.
        if (live) _ = UpdateLiveTitleAsync(_tuneGeneration);
    }

    /// <summary>
    /// Play a multi-view started through the page. The stream comes straight from the tablo-web
    /// server (with its sign-in cookie); every pane's audio is a separate audio track in it, so moving
    /// the sound is a track change here plus a note to the server to move its yellow border.
    /// </summary>
    private void ShowMosaicPlayer(string relativeUrl, string id, string channelsJson, string layout)
    {
        if (Server.MultiView.BaseUrl is not { } server)
        {
            Toast.MakeText(this, "The multi-view server is no longer available.", ToastLength.Long)!.Show();
            ClosePagePlayer();
            return;
        }

        var labels = new List<string>();
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(channelsJson);
            foreach (var c in doc.RootElement.EnumerateArray())
            {
                var number = c.TryGetProperty("number", out var n) ? n.GetString() : "";
                var call = c.TryGetProperty("callSign", out var cs) ? cs.GetString() : "";
                labels.Add($"{number} {call}".Trim());
            }
        }
        catch { /* labels are only for the on-screen note */ }

        ShowNativePlayer(new Uri(server, relativeUrl).AbsoluteUri, "Multi-view", string.Join(" · ", labels),
            0, live: true, path: "", cookieOverride: Server.MultiView.CookieHeader);
        _mosaicId = id;
        _mosaicLabels = labels;
        _mosaicPane = 0;
        _mosaicSpotlight = layout == "spotlight";
        _mosaicFocus = false;
        _mosaicMoveSeq = 0;
        ShowMosaicBanner();
        if (_mosaicSpotlight) _ = WatchBreaksAsync(id);
    }

    /// <summary>← / →: move the sound to the previous / next pane, and enlarge it when the server
    /// can. ↑ / ↓ (delta 0) goes back to equal sizes.</summary>
    private void StepMosaicPane(int delta)
    {
        if (delta == 0 && !_mosaicFocus) return;
        _mosaicPresses++;
        var count = Math.Max(_mosaicLabels.Count, 1);
        _mosaicPane = ((_mosaicPane + delta) % count + count) % count;
        _mosaicFocus = _mosaicSpotlight && delta != 0;
        ApplyMosaicAudio();
        ShowMosaicBanner();
        // Left also asks for a minute without commercial moves, for when one was wrong or unwanted.
        TellMosaicServer(auto: false, hold: delta < 0);
    }

    // Sends go one after another: two quick presses arriving the wrong way round would leave the
    // big picture on one channel and the sound on another.
    private Task _mosaicSend = Task.CompletedTask;

    private void TellMosaicServer(bool auto, bool hold = false)
    {
        if (_mosaicId is not { } id) return;
        var body = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { pane = _mosaicPane, focus = _mosaicFocus, auto, hold });
        _mosaicSend = _mosaicSend.ContinueWith(
            _ => Server.MultiView.ForwardAsync("POST", $"/api/mosaic/{id}/audio", body), TaskScheduler.Default).Unwrap();
    }

    /// <summary>
    /// While a channel is enlarged the server watches for its commercials and says which pane to go
    /// to. The sound is switched here, so ask often; the answer is a few bytes from memory.
    /// </summary>
    private async Task WatchBreaksAsync(string id)
    {
        while (_mosaicId == id)
        {
            await Task.Delay(1000);
            if (_mosaicId != id) return;
            var presses = _mosaicPresses;
            try
            {
                var (status, _, bytes) = await Task.Run(() => Server.MultiView.ForwardAsync("GET", $"/api/mosaic/{id}", null));
                if (status != 200 || _mosaicId != id) continue;
                using var doc = System.Text.Json.JsonDocument.Parse(bytes);
                if (!doc.RootElement.TryGetProperty("move", out var move)
                    || move.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                var seq = move.GetProperty("seq").GetInt32();
                var pane = move.GetProperty("pane").GetInt32();
                if (seq == _mosaicMoveSeq) continue;
                _mosaicMoveSeq = seq;
                // Only while a channel is enlarged, and never over a press made in the meantime.
                if (!_mosaicFocus || presses != _mosaicPresses || pane == _mosaicPane) continue;
                _mosaicPane = pane;
                ApplyMosaicAudio();
                TellMosaicServer(auto: true);
            }
            catch (Exception ex) { Log.Debug(Tag, $"Watching for commercials: {ex.Message}"); }
        }
    }

    /// <summary>Select the audio track for the current pane. The audio renditions are in pane order;
    /// they may arrive as one track group or one group each, so count across all of them.</summary>
    private void ApplyMosaicAudio()
    {
        if (_mosaicId is null || _player is not { } p) return;
        var index = 0;
        foreach (var item in p.CurrentTracks.Groups)
        {
            if (item is not Tracks.Group group || group.Type != C.TrackTypeAudio) continue;
            for (var t = 0; t < group.Length; t++, index++)
            {
                if (index != _mosaicPane) continue;
                if (group.IsTrackSelected(t)) return;
                p.TrackSelectionParameters = p.TrackSelectionParameters.BuildUpon()
                    .SetOverrideForType(new TrackSelectionOverride(group.MediaTrackGroup, t))!
                    .Build()!;
                return;
            }
        }
    }

    private void ShowMosaicBanner()
    {
        if (_overlayTitle is not { } t) return;
        var name = _mosaicPane < _mosaicLabels.Count ? _mosaicLabels[_mosaicPane] : $"pane {_mosaicPane + 1}";
        t.Text = $"Sound: {_mosaicPane + 1} · {name}";
        SetNativeTitleVisible(true);
        var shown = _mosaicPane;
        _overlayHandler.PostDelayed(() => { if (_mosaicId is not null && shown == _mosaicPane) SetNativeTitleVisible(false); }, 2500);
    }

    /// <summary>
    /// A live stream can drop (a weak channel, a busy tuner). Try the same playlist once, then ask
    /// the Tablo for the channel again, since a stream nobody fetched for a while is gone for good.
    /// A recording that fails just closes.
    /// </summary>
    private void OnNativePlayerError()
    {
        if (!_nativePlayerActive || _player is null) return;
        if (_nativeLive && _nativeErrorRetries < 3)
        {
            _nativeErrorRetries++;
            if (_nativeErrorRetries >= 2 && _nativePath.Length > 0)
            {
                _ = TuneAsync(_nativePath, ++_tuneGeneration, 1500);
                return;
            }
            _overlayHandler.PostDelayed(() =>
            {
                if (!_nativePlayerActive || _player is not { } pp) return;
                // Preparing in place re-reads whatever just broke the player (a corrupt timestamp,
                // say); the live edge is a few seconds past it.
                if (_nativeLive) pp.SeekToDefaultPosition();
                pp.Prepare();
                pp.Play();
            }, 1500);
            return;
        }
        CloseNativePlayer();
    }

    /// <summary>
    /// Pause and rewind on live TV: the Tablo's live playlist keeps every segment since the channel
    /// was tuned, so all of it is seekable. Left alone, ExoPlayer treats time far behind its target
    /// offset as drift, speeding up to catch up or jumping back to the edge; a fixed 1x speed and a
    /// very large maximum offset keep the picture exactly where it was paused.
    /// </summary>
    private static MediaItem BuildMediaItem(string url, bool live)
    {
        if (!live) return MediaItem.FromUri(url)!;
        return new MediaItem.Builder()
            .SetUri(url)!
            .SetLiveConfiguration(new MediaItem.LiveConfiguration.Builder()
                .SetTargetOffsetMs(LiveOffsetMs)!
                .SetMaxOffsetMs(12 * 3600 * 1000L)!
                .SetMinPlaybackSpeed(1f)!
                .SetMaxPlaybackSpeed(1f)!
                .Build())!
            .Build()!;
    }

    /// <summary>Up/Down on live TV: move one channel along the Live TV list (antenna and free
    /// streaming channels kept apart, wrapping at the ends). Shows the channel at once and tunes
    /// only once the presses stop.</summary>
    private async void StepChannel(int delta)
    {
        var from = _targetPath ?? _nativePath;
        if (from.Length == 0) return;
        var generation = ++_tuneGeneration;

        // Never wait for the channel list here: a key press has to move the moment it is pressed.
        // A stale list is refreshed in the background, and only the very first press — before
        // there is any list at all — waits, and then only if opening the player has not already
        // fetched one.
        if (_lineup is null) await RefreshLineupAsync();
        else if (DateTime.UtcNow - _lineupFetchedUtc > TimeSpan.FromMinutes(1)) _ = RefreshLineupAsync();

        if (!_nativePlayerActive || _lineup is not { Count: > 0 } all) return;

        var current = all.FindIndex(n => n.Channel.Path == from);
        var fast = current >= 0 && all[current].Channel.IsFast;
        var list = all.Where(n => n.Channel.IsFast == fast).ToList();
        var index = list.FindIndex(n => n.Channel.Path == from);
        var next = list[index < 0 ? 0 : ((index + delta) % list.Count + list.Count) % list.Count];

        _targetPath = next.Channel.Path;
        ShowChannelBanner(next);
        await TuneAsync(next.Channel.Path, generation, ChannelSettleMs);
    }

    /// <summary>Fetch the Live TV line-up for channel up/down. Safe to call while one is running.</summary>
    private async Task RefreshLineupAsync()
    {
        if (Interlocked.Exchange(ref _lineupRefreshing, 1) == 1) return;
        try
        {
            var lineup = await Task.Run(Server.NowAsync);
            if (lineup.Count > 0) { _lineup = lineup; _lineupFetchedUtc = DateTime.UtcNow; }
        }
        catch { /* keep whatever list we had */ }
        finally { Interlocked.Exchange(ref _lineupRefreshing, 0); }
    }

    private void ShowChannelBanner(NowDto now)
    {
        if (_overlayTitle is not { } t) return;
        _shownAiring = now.Airing;
        t.Text = LiveTitleText(now.Channel, now.Airing);
        SetNativeTitleVisible(true);
    }

    /// <summary>
    /// The time now, then the page's two player-heading lines (showLiveTitle in app.js), then when
    /// the show runs: "6:23 PM / title / channel / 6 – 7 PM". It answers "how long has
    /// this got left" without leaving the show.
    /// </summary>
    private string LiveTitleText(ChannelDto channel, AiringDto? airing)
    {
        var name = ChannelLabel(channel);
        // The clock leads; the show's own times sit under its name.
        var now = Clock(DateTimeOffset.Now, ampm: true, always: true);
        if (airing is null) return $"{now}\n{name}";
        var heading = string.IsNullOrEmpty(airing.Subtitle)
            ? $"{airing.Title}\n{name}"
            : $"{airing.Title}\n{name} · {airing.Subtitle}";
        var span = AiringSpan(airing);
        return span.Length > 0 ? $"{now}\n{heading}\n{span}" : $"{now}\n{heading}";
    }

    /// <summary>
    /// "4.2 Fox", not "4.2 KXYZD2": a bare call sign means nothing from the
    /// couch. A channel whose name is already a brand (Heroes, Bounce, COZI-TV) keeps it; a call
    /// sign becomes its network, and a subchannel whose own network is filler (KXYZDT) borrows
    /// its main channel's (4.1 FOX). Independents with no network keep the call sign.
    /// </summary>
    private string ChannelLabel(ChannelDto channel)
    {
        var label = channel.CallSign;
        if (LooksLikeCallSign(channel.CallSign))
        {
            var major = channel.Number.Split('.')[0];
            var main = _lineup?.Find(n => n.Channel.Number == $"{major}.1")?.Channel;
            label = NetworkName(channel.Network) ?? NetworkName(main?.Network) ?? channel.CallSign;
        }
        return $"{channel.Number} {label}".Trim();
    }

    private static bool LooksLikeCallSign(string s) =>
        System.Text.RegularExpressions.Regex.IsMatch(s ?? "", @"^[KW][A-Z]{2,3}(-?(TV|HD|DT|LD|CD|D?\d))*$");

    /// <summary>A real network's display name, or null for filler ("KXYZDT", "INDEPENDENT").</summary>
    private static string? NetworkName(string? network)
    {
        if (string.IsNullOrWhiteSpace(network)) return null;
        var n = network.Trim().ToUpperInvariant();
        if (n == "INDEPENDENT" || LooksLikeCallSign(n) || n.EndsWith("DT")) return null;
        return n switch { "FOX" => "Fox", _ => n.Length <= 4 ? n : network.Trim() };
    }

    /// <summary>"6 – 7 PM", "6:30 – 7 PM", "11:30 AM – 12:30 PM" in the stick's time zone.</summary>
    internal static string AiringSpan(AiringDto airing)
    {
        if (!TryAiringWindow(airing, out var s, out var e)) return "";
        var start = s.ToLocalTime();
        var end = e.ToLocalTime();
        var sameHalf = start.Hour < 12 == end.Hour < 12;
        return $"{Clock(start, ampm: !sameHalf)} – {Clock(end, ampm: true)}";
    }

    private static string Clock(DateTimeOffset t, bool ampm, bool always = false)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var text = t.Minute == 0 && !always ? t.ToString("%h", inv) : t.ToString("h:mm", inv);
        return ampm ? $"{text} {t.ToString("tt", inv)}" : text;
    }

    private static bool TryAiringWindow(AiringDto airing, out DateTimeOffset start, out DateTimeOffset end)
    {
        end = default;
        if (!DateTimeOffset.TryParse(airing.Start, out start)) return false;
        end = start.AddSeconds(airing.DurationSeconds);
        return true;
    }

    /// <summary>
    /// Points the title at whatever is on screen. It used to be fixed at tune-in, so a channel
    /// left on for the evening paused to the name of the first show of it. The moment being
    /// watched is now minus however far a pause or rewind has left playback behind live; the
    /// line-up is re-read only when what it said was on has ended.
    /// </summary>
    private async Task UpdateLiveTitleAsync(int generation)
    {
        if (!_nativeLive || _nativePath.Length == 0) return;
        var path = _nativePath;
        var now = DateTimeOffset.UtcNow;
        var entry = _lineup?.Find(n => n.Channel.Path == path);
        var stale = entry?.Airing is { } known
            ? !TryAiringWindow(known, out _, out var end) || end <= now
            : entry is null || DateTime.UtcNow - _lineupFetchedUtc > TimeSpan.FromMinutes(1);
        if (stale)
        {
            await RefreshLineupAsync();
            if (generation != _tuneGeneration || !_nativePlayerActive || _nativePath != path) return;
            entry = _lineup?.Find(n => n.Channel.Path == path);
        }
        if (entry is null) return;

        if (entry.Airing is { } current && !_nativeAirings.Exists(a => a.Start == current.Start))
            _nativeAirings.Add(current);

        var behindMs = _player is { } p ? LiveBehindMs(p) : 0;
        var watched = DateTimeOffset.UtcNow.AddMilliseconds(-(behindMs + LiveOffsetMs));
        var airing = _nativeAirings.Find(a =>
            TryAiringWindow(a, out var s, out var e) && s <= watched && watched < e) ?? entry.Airing;
        _shownAiring = airing;
        if (_overlayTitle is { } t) t.Text = LiveTitleText(entry.Channel, airing);
    }

    /// <summary>Tune <paramref name="path"/> into the open player, unless a newer press has
    /// superseded it by the time the delay or the tune finishes.</summary>
    private async Task TuneAsync(string path, int generation, int delayMs)
    {
        if (delayMs > 0) await Task.Delay(delayMs);
        if (generation != _tuneGeneration || !_nativePlayerActive) return;

        PlayDto? play = null;
        _tuningPath = path;
        try { play = await Task.Run(() => Server.PlayAsync(path, live: true, 0, 0)); }
        catch { /* reported below */ }
        finally { if (generation == _tuneGeneration) _tuningPath = null; }

        if (generation != _tuneGeneration || !_nativePlayerActive || _player is not { } p) return;
        if (play is null || string.IsNullOrEmpty(play.Url))
        {
            _targetPath = null;
            SetNativeTitleVisible(false);
            Toast.MakeText(this, "Could not tune that channel - no signal, or every tuner is busy.",
                ToastLength.Long)!.Show();
            return;
        }

        _nativePath = path;
        _targetPath = null;
        _nativeAirings.Clear();
        _ = UpdateLiveTitleAsync(generation);
        p.SetMediaItem(BuildMediaItem(play.Url.StartsWith("http") ? play.Url : HomeUrl + play.Url, live: true));
        p.Prepare();
        p.Play();

        _overlayHandler.PostDelayed(() =>
        {
            if (generation == _tuneGeneration) SetNativeTitleVisible(false);
        }, 2500);
    }

    /// <summary>The title (shown while paused or changing channel) and a bottom time line.</summary>
    private void BuildNativeOverlay(string title, string subtitle)
    {
        var overlay = new FrameLayout(this)
        {
            LayoutParameters = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent)
        };

        _overlayTitle = new TextView(this)
        {
            Text = string.IsNullOrEmpty(subtitle) ? title : $"{title}\n{subtitle}",
            TextSize = 26,
            Gravity = GravityFlags.Center,
            LayoutParameters = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center)
        };
        _overlayTitle.SetTextColor(Android.Graphics.Color.White);
        _overlayTitle.LayoutParameters = new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { Gravity = GravityFlags.CenterHorizontal };

        _overlayInfo = new TextView(this)
        {
            TextSize = 17,
            Gravity = GravityFlags.Center,
            Visibility = ViewStates.Gone,
            LayoutParameters = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { Gravity = GravityFlags.CenterHorizontal, TopMargin = Dp(10) }
        };
        _overlayInfo.SetMaxLines(8);
        _overlayInfo.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        _overlayInfo.SetMaxWidth(Dp(760));
        _overlayInfo.SetTextColor(Android.Graphics.Color.Argb(235, 225, 230, 236));

        // A dark rounded panel behind it: bare white text vanished over a bright picture.
        var panel = new Android.Graphics.Drawables.GradientDrawable();
        panel.SetColor(Android.Graphics.Color.Argb(220, 0, 0, 0));
        panel.SetCornerRadius(Dp(14));
        _overlayPanel = new LinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Background = panel,
            LayoutParameters = new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Center)
        };
        _overlayPanel.SetPadding(Dp(28), Dp(16), Dp(28), Dp(16));
        _overlayPanel.LayoutChange += OnTitlePanelLayoutChange;
        _drifting = false;
        _overlayPanel.AddView(_overlayTitle);
        _overlayPanel.AddView(_overlayInfo);
        overlay.AddView(_overlayPanel);

        var bottom = new LinearLayout(this) { Orientation = Orientation.Vertical };
        bottom.SetPadding(Dp(24), Dp(8), Dp(24), Dp(24));
        bottom.LayoutParameters = new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom);

        _overlayProgress = new AProgressBar(this, null, Android.Resource.Attribute.ProgressBarStyleHorizontal)
        {
            Max = 1000,
            LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(6))
        };
        _overlayTime = new TextView(this) { Gravity = GravityFlags.CenterHorizontal, TextSize = 14 };
        _overlayTime.SetTextColor(Android.Graphics.Color.White);
        _overlayTime.SetShadowLayer(6, 0, 0, Android.Graphics.Color.Black);
        bottom.AddView(_overlayProgress);
        bottom.AddView(_overlayTime);
        overlay.AddView(bottom);
        _overlayBottom = bottom;

        _root.AddView(overlay);
        _nativeOverlay = overlay;
    }

    /// <summary>Shows the bottom bar and hides it again after <see cref="BarHideMs"/>. A paused
    /// recording keeps its position bar up until play. Live's bar (only ever "LIVE -m:ss", how far
    /// behind live you are) hides even while paused: it shows on pause/play, a
    /// rewind/FF and Menu, then gets out of the way.</summary>
    private void ShowNativeBar()
    {
        if (_overlayBottom is not { } bar) return;
        bar.Visibility = ViewStates.Visible;
        var generation = ++_barGeneration;
        _overlayHandler.PostDelayed(() =>
        {
            if (generation != _barGeneration || !_nativePlayerActive) return;
            if (!_nativeLive && _player is { PlayWhenReady: false }) return; // paused recording: stays up until play
            if (_overlayBottom is { } b) b.Visibility = ViewStates.Gone;
        }, BarHideMs);
    }

    private int _infoGeneration;
    private bool _infoOpen;

    /// <summary>Menu's panel closes itself after this long if not closed with Menu.</summary>
    private const int InfoTimeoutMs = 15000;

    /// <summary>Menu while playing opens the info panel; Menu again closes it. Live refreshes
    /// the title first, so the clock and the show's times are current.</summary>
    private void ToggleNativeInfo()
    {
        if (_mosaicId is not null) ShowMosaicBanner();
        else if (_infoOpen) HideNativeInfo();
        else ShowNativeInfo();
    }

    private void ShowNativeInfo()
    {
        var generation = ++_infoGeneration;
        SetNativeTitleVisible(true);
        _infoOpen = true;
        ShowNativeBar();
        if (_nativeLive) _ = ShowLiveDetailsAsync(generation);
        _overlayHandler.PostDelayed(() =>
        {
            if (generation == _infoGeneration && _infoOpen) HideNativeInfo();
        }, InfoTimeoutMs);
    }

    private void HideNativeInfo()
    {
        ++_infoGeneration;
        // Paused playback keeps its title up, as it always has; only the details go.
        if (_player is { PlayWhenReady: false })
        {
            SetNativeTitleVisible(true);
            return;
        }
        SetNativeTitleVisible(false);
    }

    /// <summary>The guide's description under the live title, when it has one.</summary>
    private async Task ShowLiveDetailsAsync(int generation)
    {
        await UpdateLiveTitleAsync(_tuneGeneration);
        if (generation != _infoGeneration || !_nativePlayerActive) return;
        if (_shownAiring is not { } airing || _overlayInfo is not { } info) return;

        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(airing.Description)) lines.Add(airing.Description.Trim());
        if (airing is { IsMovie: true, Year: { } year }) lines.Add(year.ToString());
        if (lines.Count == 0) return;

        info.Text = string.Join("\n\n", lines);
        if (_overlayPanel is { Visibility: ViewStates.Visible }) info.Visibility = ViewStates.Visible;
    }

    private void SetNativeTitleVisible(bool visible)
    {
        // Anything else touching the title (pause, channel banner, its timers) ends Menu's panel;
        // ShowNativeInfo sets it open again after calling this.
        _infoOpen = false;
        if (_overlayPanel is { } t) t.Visibility = visible ? ViewStates.Visible : ViewStates.Gone;
        // Pause and channel-change show the title alone; only Menu adds the details under it.
        if (_overlayInfo is { } i) i.Visibility = ViewStates.Gone;
        UpdateTitleDrift();
    }

    // While paused the title panel moves around the screen instead of sitting dead centre over
    // the frozen frame, which also
    // spares the panel from burn-in. It alternates between arcade styles every DriftSwitchMs, and each pause starts with the other style from the last one:
    //  - Pong: drifts diagonally and bounces off the edges. Each leg is one straight
    //    ViewPropertyAnimator run to the next edge, so nothing runs between bounces.
    //  - Invaders: marches sideways in jerky steps, drops a row and turns round at each edge,
    //    one step at a time, getting faster as it gets lower.
    //    Back to the top once it reaches the bottom.
    //  - Maze (Pac-Man-like): the screen fills with dots; the panel glides in straight runs,
    //    heading for the most dots, out one side and back in the other through the "tunnel",
    //    clearing them (a cleared board refills after a short beat).
    // The three take turns: Pong, Invaders, Maze.
    // Playing (channel banner, Menu while playing) stays centred.
    private enum DriftStyle { Pong, Invaders, PacMan }
    private bool _drifting;
    private DriftStyle _driftStyle, _nextDriftStyle = DriftStyle.Pong;
    private int _driftDirX = 1, _driftDirY = 1;
    private long _driftStartedMs;
    // Reused for every leg/step: a new Java peer each time would never be collected.
    private Java.Lang.Runnable? _driftLegRunnable, _invaderStepRunnable, _driftSwitchRunnable, _pacLegRunnable, _mazeTickRunnable;
    private int _pacDx = 1, _pacDy;
    private Android.Views.Animations.LinearInterpolator? _driftInterpolator;
    private const int DriftSpeedXDp = 45;    // Pong: dp per second, sideways
    private const int DriftSpeedYDp = 30;    // Pong: dp per second, up/down
    private const int DriftMarginDp = 24;    // keep this far off the screen edges
    private const int DriftSwitchMs = 60000; // swap styles this often while paused
    private const int InvaderStepDp = 18;    // Invaders: one sideways step
    private const int InvaderDropDp = 36;    // Invaders: one row down at an edge
    private const int InvaderSlowMs = 650;   // step interval at the top of the screen...
    private const int InvaderFastMs = 220;   // ...and at the bottom
    private const int PacCellDp = 48;        // Pac-Man: grid size; turns happen every 2-6 cells
    private const int PacSpeedDp = 90;       // Pac-Man: dp per second
    private const int MazeTickMs = 50;       // how often the dots under the panel get eaten
    private const int MazeDotCellDp = 40;
    private const int MazeRefillMs = 800;    // pause on a cleared board before it refills

    private void UpdateTitleDrift()
    {
        var want = _nativePlayerActive
                   && _player is { PlayWhenReady: false }
                   && _overlayPanel is { Visibility: ViewStates.Visible };
        if (want && !_drifting) StartTitleDrift();
        else if (!want && _drifting) StopTitleDrift();
    }

    private static DriftStyle NextStyle(DriftStyle s) => s switch
    {
        DriftStyle.Pong => DriftStyle.Invaders,
        DriftStyle.Invaders => DriftStyle.PacMan,
        _ => DriftStyle.Pong,
    };

    private void StartTitleDrift()
    {
        if (_overlayPanel is not { } panel) return;
        _drifting = true;
        _driftLegRunnable ??= new Java.Lang.Runnable(DriftLeg);
        _invaderStepRunnable ??= new Java.Lang.Runnable(InvaderStep);
        _driftSwitchRunnable ??= new Java.Lang.Runnable(SwitchDriftStyle);
        _pacLegRunnable ??= new Java.Lang.Runnable(PacLeg);
        _mazeTickRunnable ??= new Java.Lang.Runnable(MazeTick);
        _driftInterpolator ??= new Android.Views.Animations.LinearInterpolator();
        _driftStyle = _nextDriftStyle;
        _nextDriftStyle = NextStyle(_driftStyle);
        _driftStartedMs = SystemClock.UptimeMillis();
        BeginDriftStyle(panel);
    }

    private void BeginDriftStyle(AView panel)
    {
        _driftDirX = Random.Shared.Next(2) == 0 ? -1 : 1;
        _driftDirY = Random.Shared.Next(2) == 0 ? -1 : 1;
        switch (_driftStyle)
        {
            case DriftStyle.Pong: DriftLeg(); break;
            case DriftStyle.Invaders: panel.PostDelayed(_invaderStepRunnable!, InvaderSlowMs); break;
            default: BeginMaze(panel); break;
        }
        panel.PostDelayed(_driftSwitchRunnable!, DriftSwitchMs);
    }

    private void SwitchDriftStyle()
    {
        if (!_drifting || _overlayPanel is not { } panel) return;
        CancelDriftMotion(panel);
        _driftStyle = NextStyle(_driftStyle);
        _nextDriftStyle = NextStyle(_driftStyle);
        BeginDriftStyle(panel);
    }

    private void CancelDriftMotion(AView panel)
    {
        panel.Animate()!.Cancel();
        if (_driftLegRunnable is { } leg) panel.RemoveCallbacks(leg);
        if (_invaderStepRunnable is { } step) panel.RemoveCallbacks(step);
        if (_driftSwitchRunnable is { } sw) panel.RemoveCallbacks(sw);
        if (_pacLegRunnable is { } pl) panel.RemoveCallbacks(pl);
        if (_mazeTickRunnable is { } mt) panel.RemoveCallbacks(mt);
        EndMaze(panel);
    }

    private void StopTitleDrift()
    {
        // A blink of a "pause" (the player's own start-up, a quick pause/play) doesn't use up a
        // style: the next real pause gets the one this would have shown.
        if (_drifting && SystemClock.UptimeMillis() - _driftStartedMs < 1500) _nextDriftStyle = _driftStyle;
        _drifting = false;
        if (_overlayPanel is not { } panel) return;
        CancelDriftMotion(panel);
        panel.TranslationX = 0;
        panel.TranslationY = 0;
    }

    /// <summary>Restart Pong's current leg when the panel changes size (live title refresh,
    /// Menu's details), so a bigger panel never runs off the screen. Invaders re-measures on
    /// every step anyway.</summary>
    private void OnTitlePanelLayoutChange(object? sender, AView.LayoutChangeEventArgs e)
    {
        if (!_drifting || _driftStyle != DriftStyle.Pong || _overlayPanel is not { } panel) return;
        if (e.Right - e.Left == e.OldRight - e.OldLeft && e.Bottom - e.Top == e.OldBottom - e.OldTop) return;
        panel.Animate()!.Cancel();
        panel.RemoveCallbacks(_driftLegRunnable!);
        panel.Post(_driftLegRunnable!);
    }

    /// <summary>How far the panel may move from its centred layout position, each way.</summary>
    private bool DriftBounds(AView panel, AView area, out float maxX, out float maxY)
    {
        maxX = maxY = 0;
        if (panel.Width == 0 || area.Width == 0) return false;
        float margin = Dp(DriftMarginDp);
        maxX = Math.Max(0f, (area.Width - panel.Width) / 2f - margin);
        maxY = Math.Max(0f, (area.Height - panel.Height) / 2f - margin);
        return true;
    }

    private void DriftLeg()
    {
        if (!_drifting || _driftStyle != DriftStyle.Pong || _overlayPanel is not { } panel || _nativeOverlay is not { } area) return;
        if (!DriftBounds(panel, area, out var maxX, out var maxY)) { panel.PostDelayed(_driftLegRunnable!, 100); return; }

        // The panel is laid out centred; translation moves it from there.
        var x = Math.Clamp(panel.TranslationX, -maxX, maxX);
        var y = Math.Clamp(panel.TranslationY, -maxY, maxY);
        // Bounce off whichever edge we're at.
        if (x >= maxX - 0.5f) _driftDirX = -1; else if (x <= -maxX + 0.5f) _driftDirX = 1;
        if (y >= maxY - 0.5f) _driftDirY = -1; else if (y <= -maxY + 0.5f) _driftDirY = 1;

        float vx = maxX > 0 ? _driftDirX * Dp(DriftSpeedXDp) : 0;
        float vy = maxY > 0 ? _driftDirY * Dp(DriftSpeedYDp) : 0;
        if (vx == 0 && vy == 0) { panel.TranslationX = 0; panel.TranslationY = 0; return; } // no room
        var tx = vx > 0 ? (maxX - x) / vx : vx < 0 ? (x + maxX) / -vx : float.MaxValue;
        var ty = vy > 0 ? (maxY - y) / vy : vy < 0 ? (y + maxY) / -vy : float.MaxValue;
        var t = Math.Max(0.05f, Math.Min(tx, ty)); // seconds to the next edge

        panel.TranslationX = x;
        panel.TranslationY = y;
        panel.Animate()!
            .TranslationX(Math.Clamp(x + vx * t, -maxX, maxX))!
            .TranslationY(Math.Clamp(y + vy * t, -maxY, maxY))!
            .SetDuration((long)(t * 1000))!
            .SetInterpolator(_driftInterpolator)!
            .WithEndAction(_driftLegRunnable)!
            .Start();
    }

    private void PacLeg()
    {
        if (!_drifting || _driftStyle != DriftStyle.PacMan || _overlayPanel is not { } panel || _nativeOverlay is not { } area) return;
        if (!DriftBounds(panel, area, out var maxX, out var maxY)) { panel.PostDelayed(_pacLegRunnable!, 100); return; }

        var x = Math.Clamp(panel.TranslationX, -maxX, maxX);
        var y = Math.Clamp(panel.TranslationY, -maxY, maxY);
        float cell = Dp(PacCellDp);

        // Through the tunnel: running off one side brings it back in on the other, same way.
        var atSide = _pacDx != 0 && maxX > 0 && (_pacDx > 0 ? x >= maxX - 0.5f : x <= -maxX + 0.5f);
        if (atSide) x = -x;
        else
        {
            // Pick the next direction: never straight back, usually a turn, only where there's room.
            var options = new List<(int dx, int dy)>();
            foreach (var d in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            {
                if (d.Item1 == -_pacDx && d.Item2 == -_pacDy) continue;
                if (d.Item2 != 0 && (maxY < cell || (d.Item2 > 0 ? y >= maxY - 0.5f : y <= -maxY + 0.5f))) continue;
                options.Add(d);
            }
            if (options.Count == 0) options.Add((-_pacDx, -_pacDy));
            // Usually head for the most uneaten dots; now and then wander.
            var pick = options[Random.Shared.Next(options.Count)];
            if (_mazeDots is { Remaining: > 0 } dots && Random.Shared.Next(4) != 0)
            {
                var best = -1;
                foreach (var o in options)
                {
                    var tx2 = Math.Clamp(x + o.dx * cell * 4, -maxX, maxX);
                    var ty2 = Math.Clamp(y + o.dy * cell * 4, -maxY, maxY);
                    var l = (area.Width - panel.Width) / 2f;
                    var t = (area.Height - panel.Height) / 2f;
                    var n = dots.CountInside(l + Math.Min(x, tx2), t + Math.Min(y, ty2),
                        l + Math.Max(x, tx2) + panel.Width, t + Math.Max(y, ty2) + panel.Height);
                    if (n > best) { best = n; pick = o; }
                }
            }
            (_pacDx, _pacDy) = pick;
            if (_pacDx == 0 && _pacDy == 0) _pacDx = 1;
        }

        var dist = cell * Random.Shared.Next(2, 7);
        var nx = Math.Clamp(x + _pacDx * dist, -maxX, maxX);
        var ny = Math.Clamp(y + _pacDy * dist, -maxY, maxY);
        var moved = Math.Abs(nx - x) + Math.Abs(ny - y);
        panel.TranslationX = x;
        panel.TranslationY = y;
        if (moved < 1) { panel.PostDelayed(_pacLegRunnable!, 50); return; } // boxed in: pick again
        panel.Animate()!
            .TranslationX(nx)!
            .TranslationY(ny)!
            .SetDuration((long)(moved * 1000 / Dp(PacSpeedDp)))!
            .SetInterpolator(_driftInterpolator)!
            .WithEndAction(_pacLegRunnable)!
            .Start();
    }

    private MazeDotsView? _mazeDots;
    private long _refillDueMs = -1;

    private void BeginMaze(AView panel)
    {
        if (_nativeOverlay is not { } area) return;
        if (_mazeDots is null)
        {
            _mazeDots = new MazeDotsView(this);
            area.AddView(_mazeDots, 0, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        }
        _mazeDots.Visibility = ViewStates.Visible;
        _mazeDots.Cols = 0; // laid out afresh on the first tick, at the overlay's real size
        _refillDueMs = -1;
        (_pacDx, _pacDy) = (_driftDirX, 0);
        PacLeg();
        panel.PostDelayed(_mazeTickRunnable!, MazeTickMs);
    }

    private void EndMaze(AView panel)
    {
        if (_mazeDots is { } d) d.Visibility = ViewStates.Gone;
    }

    private void MazeTick()
    {
        if (!_drifting || _driftStyle != DriftStyle.PacMan || _overlayPanel is not { } panel
            || _nativeOverlay is not { } area || _mazeDots is not { } dots) return;
        panel.PostDelayed(_mazeTickRunnable!, MazeTickMs);
        var now = SystemClock.UptimeMillis();
        if (area.Width == 0 || panel.Width == 0) return;
        if (dots.Cols == 0)
            dots.Reset(area.Width, area.Height, Dp(MazeDotCellDp), Dp(DriftMarginDp), Dp(4), Dp(10));

        // The panel's box in overlay pixels (it is laid out centred; translation moves it).
        var left = (area.Width - panel.Width) / 2f + panel.TranslationX;
        var top = (area.Height - panel.Height) / 2f + panel.TranslationY;
        dots.EatInside(left, top, left + panel.Width, top + panel.Height);
        if (dots.Remaining == 0 && _refillDueMs < 0) _refillDueMs = now + MazeRefillMs;
        if (_refillDueMs >= 0 && now >= _refillDueMs) { _refillDueMs = -1; dots.Refill(); }
    }

    /// <summary>The Maze style's dots, drawn in one view (hundreds of child views would be far
    /// too heavy for the Stick). Corner dots are big.</summary>
    private sealed class MazeDotsView : AView
    {
        private readonly Android.Graphics.Paint _paint = new(Android.Graphics.PaintFlags.AntiAlias)
        { Color = Android.Graphics.Color.Argb(235, 255, 220, 180) };
        private bool[] _eaten = Array.Empty<bool>();
        private float _ox, _oy, _cell = 1, _r, _bigR;
        public int Cols, Rows, Remaining;

        public MazeDotsView(Android.Content.Context context) : base(context) { }
        public MazeDotsView(IntPtr handle, JniHandleOwnership transfer) : base(handle, transfer) { }

        public void Reset(int width, int height, float cell, float margin, float r, float bigR)
        {
            (_cell, _r, _bigR) = (cell, r, bigR);
            Cols = Math.Max(1, (int)((width - 2 * margin) / cell) + 1);
            Rows = Math.Max(1, (int)((height - 2 * margin) / cell) + 1);
            _ox = (width - (Cols - 1) * cell) / 2f;
            _oy = (height - (Rows - 1) * cell) / 2f;
            _eaten = new bool[Cols * Rows];
            Remaining = _eaten.Length;
            Invalidate();
        }

        public void Refill()
        {
            Array.Clear(_eaten);
            Remaining = _eaten.Length;
            Invalidate();
        }

        private bool IsBig(int c, int r) => (c == 0 || c == Cols - 1) && (r == 0 || r == Rows - 1);

        private (int c0, int c1, int r0, int r1) Span(float l, float t, float rt, float b) => (
            Math.Max(0, (int)Math.Ceiling((l - _ox) / _cell)), Math.Min(Cols - 1, (int)Math.Floor((rt - _ox) / _cell)),
            Math.Max(0, (int)Math.Ceiling((t - _oy) / _cell)), Math.Min(Rows - 1, (int)Math.Floor((b - _oy) / _cell)));

        public (int ate, bool big) EatInside(float l, float t, float rt, float b)
        {
            if (Cols == 0) return (0, false);
            var (c0, c1, r0, r1) = Span(l, t, rt, b);
            int ate = 0; var big = false;
            for (var r = r0; r <= r1; r++)
                for (var c = c0; c <= c1; c++)
                {
                    var i = r * Cols + c;
                    if (_eaten[i]) continue;
                    _eaten[i] = true;
                    ate++;
                    big |= IsBig(c, r);
                }
            if (ate > 0) { Remaining -= ate; Invalidate(); }
            return (ate, big);
        }

        public int CountInside(float l, float t, float rt, float b)
        {
            if (Cols == 0) return 0;
            var (c0, c1, r0, r1) = Span(l, t, rt, b);
            var n = 0;
            for (var r = r0; r <= r1; r++)
                for (var c = c0; c <= c1; c++)
                    if (!_eaten[r * Cols + c]) n++;
            return n;
        }

        protected override void OnDraw(Android.Graphics.Canvas canvas)
        {
            for (var r = 0; r < Rows; r++)
                for (var c = 0; c < Cols; c++)
                    if (!_eaten[r * Cols + c])
                        canvas.DrawCircle(_ox + c * _cell, _oy + r * _cell, IsBig(c, r) ? _bigR : _r, _paint);
        }
    }

    private void InvaderStep()
    {
        if (!_drifting || _driftStyle != DriftStyle.Invaders || _overlayPanel is not { } panel || _nativeOverlay is not { } area) return;
        if (!DriftBounds(panel, area, out var maxX, out var maxY)) { panel.PostDelayed(_invaderStepRunnable!, 100); return; }

        var x = Math.Clamp(panel.TranslationX, -maxX, maxX);
        var y = Math.Clamp(panel.TranslationY, -maxY, maxY);
        var nx = x + _driftDirX * Dp(InvaderStepDp);
        if (nx > maxX || nx < -maxX)
        {
            // At the edge: down a row and turn round. Past the bottom, start again at the top.
            _driftDirX = -_driftDirX;
            nx = x;
            y += Dp(InvaderDropDp);
            if (y > maxY) y = -maxY;
        }
        panel.TranslationX = nx;
        panel.TranslationY = y;

        // Faster the lower it gets, like the real march.
        var depth = maxY > 0 ? (y + maxY) / (2 * maxY) : 0f;
        panel.PostDelayed(_invaderStepRunnable!, (long)(InvaderSlowMs - (InvaderSlowMs - InvaderFastMs) * depth));
    }

    private void NativeOverlayTick()
    {
        if (!_nativePlayerActive || _player is not { } p) return;
        var duration = p.Duration;
        if (_nativeLive && StallWatchdog(p)) { _overlayHandler.PostDelayed(NativeOverlayTick, 500); return; }
        if (_mosaicId is not null)
        {
            _overlayTime!.Text = "";
        }
        else if (_nativeLive)
        {
            var behind = LiveBehindMs(p);
            _overlayTime!.Text = behind > 0 ? $"LIVE  -{FormatTime(behind)}" : "";
        }
        else if (duration > 0)
        {
            _overlayProgress!.Progress = (int)(1000L * p.CurrentPosition / duration);
            _overlayTime!.Text = $"{FormatTime(p.CurrentPosition)} / {FormatTime(duration)}";
        }
        _overlayHandler.PostDelayed(NativeOverlayTick, 500);
    }

    // Stall watchdog. On a channel with damaged reception ExoPlayer can stop loading, or the decoder
    // can wedge, without reporting an error, and the picture stays frozen until the channel is tuned
    // again by hand. This does that: no progress for StallRecoverMs while we want to be playing ->
    // jump to the live edge (which also throws the stuck buffer away); stuck again within a
    // minute -> tune the channel afresh. Never while paused, and never mid-tune.
    private const long StallRecoverMs = 8000;
    private long _wdLastPosition = -1;
    private long _wdProgressAtMs;
    private long _wdLastRecoveryMs;
    private int _wdRecoveries;
    private long _wdLastLogMs;
    // When the buffer was first seen claiming to reach impossibly far past the live edge.
    private long _wdBogusSinceMs;

    /// <summary>Throw the whole buffer away and start again at the live edge. A plain
    /// SeekToDefaultPosition is not enough: when the buffer claims to reach past the target (which a
    /// corrupt timestamp makes it do), ExoPlayer seeks INSIDE that buffer and keeps the bad data.
    /// Stop() releases the media period, so the Prepare() after it reloads from scratch.</summary>
    private static void ReloadAtLiveEdge(IExoPlayer p)
    {
        p.Stop();
        p.SeekToDefaultPosition();
        p.Prepare();
        p.Play();
    }

    private void ResetStallWatchdog()
    {
        _wdLastPosition = -1;
        _wdProgressAtMs = SystemClock.ElapsedRealtime();
        _wdRecoveries = 0;
        _wdBogusSinceMs = 0;
    }

    /// <summary>True when it just kicked off a recovery (the caller skips the rest of the tick).</summary>
    private bool StallWatchdog(IExoPlayer p)
    {
        var now = SystemClock.ElapsedRealtime();
        var position = p.CurrentPosition;
        var state = p.PlaybackState;
        if (now - _wdLastLogMs >= 10000)
        {
            _wdLastLogMs = now;
            Log.Info(Tag, $"player state={state} playWhenReady={p.PlayWhenReady} pos={position} " +
                          $"dur={p.Duration} bufPos={p.BufferedPosition} ahead={p.TotalBufferedDuration}");
        }

        // A corrupt timestamp in the broadcast (seen: one video packet stamped
        // 8569.5 s between 2976.9 s and 2977.4 s) makes ExoPlayer believe it has an hour and a half
        // buffered. It stops loading, plays out the few real seconds it holds, then freezes - and
        // re-preparing in place reloads the same packet. Rejoining the live edge once it has moved
        // past the bad packet (LiveOffsetMs plus a margin) skips it.
        var duration = p.Duration;
        if (duration > 0 && p.BufferedPosition - duration > 30000)
        {
            if (_wdBogusSinceMs == 0)
            {
                _wdBogusSinceMs = now;
                Log.Warn(Tag, $"Buffered position {p.BufferedPosition} ms is {(p.BufferedPosition - duration) / 1000} s " +
                              $"past the live edge ({duration}): corrupt timestamp in the stream; rejoining live shortly");
            }
            else if (now - _wdBogusSinceMs >= LiveOffsetMs + 2000)
            {
                _wdBogusSinceMs = 0;
                _wdProgressAtMs = now;
                Log.Warn(Tag, "Rejoining live past the corrupt timestamp");
                ReloadAtLiveEdge(p);
                return true;
            }
        }
        else _wdBogusSinceMs = 0;

        var wantsToPlay = p.PlayWhenReady && _tuningPath is null &&
            (state == BasePlayer.InterfaceConsts.StateBuffering || state == BasePlayer.InterfaceConsts.StateReady);
        if (!wantsToPlay || position != _wdLastPosition)
        {
            _wdLastPosition = position;
            _wdProgressAtMs = now;
            if (_wdRecoveries > 0 && now - _wdLastRecoveryMs > 60000) _wdRecoveries = 0;
            return false;
        }
        if (now - _wdProgressAtMs < StallRecoverMs) return false;

        _wdProgressAtMs = now;
        _wdLastRecoveryMs = now;
        _wdRecoveries++;
        Log.Warn(Tag, $"Stall watchdog: no progress for {StallRecoverMs} ms (state={state}, " +
                      $"ahead={p.TotalBufferedDuration} ms, bufPos={p.BufferedPosition}, pos={position}); " +
                      $"recovery #{_wdRecoveries}");
        if (_wdRecoveries >= 2 && _nativePath.Length > 0)
        {
            _ = TuneAsync(_nativePath, ++_tuneGeneration, 0);
            return true;
        }
        ReloadAtLiveEdge(p);
        return true;
    }

    /// <summary>How far behind live playback is, beyond the normal live offset; 0 at live.</summary>
    private static long LiveBehindMs(IExoPlayer p)
    {
        var duration = p.Duration;
        if (duration <= 0) return 0;
        var behind = duration - p.CurrentPosition - LiveOffsetMs;
        return behind > 5000 ? behind : 0;
    }

    /// <summary>Left/Right on live TV. Rewinds as far back as the channel was tuned; fast-forward
    /// stops at live.</summary>
    private static void SeekLive(IExoPlayer p, long deltaMs)
    {
        var duration = p.Duration;
        if (duration <= 0) return;
        var target = p.CurrentPosition + deltaMs;
        if (target >= duration - LiveOffsetMs) p.SeekToDefaultPosition();
        else p.SeekTo(Math.Max(0, target));
    }

    private static string FormatTime(long ms)
    {
        var totalSeconds = ms / 1000;
        var h = totalSeconds / 3600;
        var m = totalSeconds % 3600 / 60;
        var s = totalSeconds % 60;
        return h > 0 ? $"{h}:{m:D2}:{s:D2}" : $"{m}:{s:D2}";
    }

    /// <summary>Tear the native player down and close the page's player panel with it.</summary>
    private void CloseNativePlayer()
    {
        _overlayHandler.RemoveCallbacksAndMessages(null);
        StopTitleDrift();
        if (_nativeOverlay is { } ov)
        {
            _root.RemoveView(ov);
            _nativeOverlay = null;
            _mazeDots = null;
            _overlayTitle = null;
            _overlayInfo = null;
            _overlayPanel = null;
            _shownAiring = null;
            _overlayTime = null;
            _overlayProgress = null;
            _overlayBottom = null;
        }
        _barGeneration++;
        if (_playerView is { } pv) { _root.RemoveView(pv); _playerView = null; }
        if (_player is { } p) { p.Release(); _player = null; }
        if (_webView.Visibility != ViewStates.Visible)
        {
            _webView.Visibility = ViewStates.Visible;
            _webView.RequestFocus();
        }

        if (!_nativePlayerActive) return;
        if (_mosaicId is { } mosaic)
            _ = Task.Run(() => Server.MultiView.ForwardAsync("POST", $"/api/mosaic/{mosaic}/stop", null));
        _mosaicId = null;
        _mosaicSpotlight = _mosaicFocus = false;
        _mosaicLabels = [];
        _nativePlayerActive = false;
        _nativeLive = false;
        _nativeErrorRetries = 0;
        _tuneGeneration++;
        _nativePath = "";
        _targetPath = null;
        _tuningPath = null;
        SetKeepScreenOn(false);
        ClosePagePlayer();
        _webView.EvaluateJavascript("window.__tvNativeTakeover = false;", null);
    }

    /// <summary>app.js closes its player panel on Escape.</summary>
    private void ClosePagePlayer() => _webView.EvaluateJavascript(
        "document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));", null);

    /// <summary>Closes the player at the end of a recording, and clears the retry count once a
    /// live stream is playing again.</summary>
    private sealed class PlayerListener(MainActivity activity) : DisposingPlayerListener
    {
        public override void OnPlaybackStateChanged(int playbackState)
        {
            if (playbackState == BasePlayer.InterfaceConsts.StateEnded) activity.CloseNativePlayer();
            else if (playbackState == BasePlayer.InterfaceConsts.StateReady) activity._nativeErrorRetries = 0;
        }

        public override void OnPlayerError(PlaybackException? error)
        {
            Log.Warn(Tag, $"Player error {error?.ErrorCodeName}: {error?.Message}");
            error?.Dispose();
            activity.OnNativePlayerError();
        }

        // Multi-view: the audio tracks appear only once the stream has loaded.
        public override void OnTracksChanged(Tracks? tracks)
        {
            activity.ApplyMosaicAudio();
            base.OnTracksChanged(tracks);
        }
    }

    // ------------------------------------------------------------------------------ remote

    // The Fire TV remote does not reliably send repeat events while a button is held, so arrows
    // run their own repeat: a long first delay (a normal press takes 150-300ms to release, which
    // must not count as a hold) and then a steady cadence.
    private const int InitialRepeatDelayMs = 400;
    private const int RepeatIntervalMs = 100;

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e is null) return base.DispatchKeyEvent(e);

        if (e.Action == KeyEventActions.Down)
        {
            if (IsDirectional(e.KeyCode) || (IsCenterKey(e.KeyCode) && !_nativePlayerActive))
            {
                // Center is pumped too while the page has focus: nav.js recognises a held Center
                // from the repeats and treats it as a long press.
                if (_heldKey != e.KeyCode)
                {
                    _heldKey = e.KeyCode;
                    _holdTicks = 0;
                    _repeatHandler.RemoveCallbacksAndMessages(null);
                    RepeatTick();
                }
                return true;
            }
            // While something plays, Menu (the three lines) is "what am I watching": the time, the
            // title, when the show runs and its description. Menu again closes it.
            if (e.KeyCode == Keycode.Menu && _nativePlayerActive)
            {
                if (e.RepeatCount == 0) ToggleNativeInfo();
                return true;
            }
            if (e.RepeatCount == 0 && HandleOneShot(e.KeyCode)) return true;
            if (_nativePlayerActive) return true;
        }
        else if (e.Action == KeyEventActions.Up && e.KeyCode == _heldKey)
        {
            _heldKey = null;
            _repeatHandler.RemoveCallbacksAndMessages(null);
            // nav.js clicks on release, so the page needs the matching key-up.
            if (!_nativePlayerActive) SendKeyToPage(e.KeyCode, KeyEventActions.Up, 0);
            return true;
        }

        // While the native player is up every key-down is handled here, so its key-up must not reach
        // the page either: nav.js would "click" whatever card is still focused behind the player.
        if (_nativePlayerActive && e.Action == KeyEventActions.Up) return true;

        return base.DispatchKeyEvent(e);
    }

    /// <summary>Hand a key to the page. Repeat counts become KeyboardEvent.repeat, which nav.js
    /// uses to tell a tap from a hold.</summary>
    private void SendKeyToPage(Keycode key, KeyEventActions action, int repeatCount)
    {
        var now = SystemClock.UptimeMillis();
        using var ev = new KeyEvent(now, now, action, key, repeatCount);
        _webView.DispatchKeyEvent(ev);
    }

    private void RepeatTick()
    {
        if (_heldKey is not { } key) return;
        PerformDirectional(key, _holdTicks);
        var delay = _holdTicks == 0 ? InitialRepeatDelayMs : RepeatIntervalMs;
        _holdTicks++;
        _repeatHandler.PostDelayed(RepeatTick, delay);
    }

    private void PerformDirectional(Keycode key, int holdTicks)
    {
        if (!_nativePlayerActive)
        {
            SendKeyToPage(key, KeyEventActions.Down, holdTicks);
            return;
        }

        if (_mosaicId is not null)
        {
            if (holdTicks == 0 && key == Keycode.DpadLeft) StepMosaicPane(-1);
            else if (holdTicks == 0 && key == Keycode.DpadRight) StepMosaicPane(+1);
            else if (holdTicks == 0) StepMosaicPane(0);
            return;
        }

        if (_nativeLive)
        {
            // Up/Down change channel; Left/Right rewind and fast-forward - but not while a channel
            // change is pending, which would seek the channel being left.
            if (key == Keycode.DpadUp) StepChannel(+1);
            else if (key == Keycode.DpadDown) StepChannel(-1);
            else if (_targetPath is null && _player is { } lp)
            {
                SeekLive(lp, (key == Keycode.DpadLeft ? -1 : 1) * SeekSeconds(holdTicks) * 1000L);
                ShowNativeBar();
            }
            return;
        }

        if (_player is not { } p) return;
        if (key == Keycode.DpadLeft) p.SeekTo(Math.Max(0, p.CurrentPosition - SeekSeconds(holdTicks) * 1000L));
        else if (key == Keycode.DpadRight) p.SeekTo(p.CurrentPosition + SeekSeconds(holdTicks) * 1000L);
        ShowNativeBar();
    }

    // 10s on the first press, 5s more per repeat while held, capped at a minute.
    private static int SeekSeconds(int repeats) => Math.Min(10 + repeats * 5, 60);

    private bool HandleOneShot(Keycode key)
    {
        if (_nativePlayerActive)
        {
            if (IsCenterKey(key) && _mosaicId is not null)
            {
                ShowMosaicBanner();   // a live composite has nothing to pause back into
                return true;
            }
            if (IsCenterKey(key))
            {
                // Mid channel-change: Center means "go there now" rather than waiting.
                if (_nativeLive && _targetPath is { } pending)
                {
                    if (_tuningPath != pending) _ = TuneAsync(pending, ++_tuneGeneration, 0);
                    return true;
                }
                if (_player is { } p)
                {
                    if (p.PlayWhenReady)
                    {
                        p.Pause();
                        SetNativeTitleVisible(true);
                        if (_nativeLive) _ = UpdateLiveTitleAsync(_tuneGeneration);
                    }
                    else { p.Play(); SetNativeTitleVisible(false); }
                    ShowNativeBar();
                }
                return true;
            }
            if (key == Keycode.Back) CloseNativePlayer();
            return true;
        }

        if (key != Keycode.Back) return false;

        // Back must never leave the app while the player panel (still tuning, or showing an error)
        // or a details sheet is open: close it instead. app.js closes either on Escape.
        if (_playerModalOpen)
        {
            ClosePagePlayer();
            return true;
        }
        if (_webView.CanGoBack()) { _webView.GoBack(); return true; }
        return false;
    }

    // ------------------------------------------------------------------------------ plumbing

    private int Dp(int value) => (int)(value * _density + 0.5f);

    private void HideSystemBars()
    {
#pragma warning disable CA1422, CS0618
        Window!.DecorView.SystemUiVisibility = (StatusBarVisibility)(
            SystemUiFlags.LayoutStable | SystemUiFlags.LayoutHideNavigation |
            SystemUiFlags.LayoutFullscreen | SystemUiFlags.HideNavigation |
            SystemUiFlags.Fullscreen | SystemUiFlags.ImmersiveSticky);
#pragma warning restore CA1422, CS0618
    }

    // The Fire TV screensaver only knows about remote presses, not video; keep the screen on
    // while something plays.
    private void SetKeepScreenOn(bool on)
    {
        if (on) Window!.AddFlags(WindowManagerFlags.KeepScreenOn);
        else Window!.ClearFlags(WindowManagerFlags.KeepScreenOn);
    }

    /// <summary>What the page script can call.</summary>
    private sealed class Bridge(MainActivity activity) : Java.Lang.Object
    {
        [JavascriptInterface]
        [Export("playNative")]
        public void PlayNative(string url, string title, string subtitle, double position, bool live, string path) =>
            activity.RunOnUiThread(() =>
            {
                try { activity.ShowNativePlayer(url, title, subtitle, position, live, path); }
                catch (Exception ex)
                {
                    Toast.MakeText(activity, $"Playback error: {ex.Message}", ToastLength.Long)!.Show();
                    activity.CloseNativePlayer();
                }
            });

        [JavascriptInterface]
        [Export("playMosaic")]
        public void PlayMosaic(string url, string id, string channelsJson, string layout) =>
            activity.RunOnUiThread(() =>
            {
                try { activity.ShowMosaicPlayer(url, id, channelsJson, layout); }
                catch (Exception ex)
                {
                    Toast.MakeText(activity, $"Multi-view error: {ex.Message}", ToastLength.Long)!.Show();
                    activity.CloseNativePlayer();
                }
            });

        [JavascriptInterface]
        [Export("playerModalState")]
        public void PlayerModalState(bool open) => activity.RunOnUiThread(() => activity._playerModalOpen = open);
    }

    private sealed class PageClient : WebViewClient
    {
        public override bool ShouldOverrideUrlLoading(AWebView? view, IWebResourceRequest? request) => false;

        public override void OnPageFinished(AWebView? view, string? url)
        {
            base.OnPageFinished(view, url);
            view?.EvaluateJavascript(PageScript, null);
        }
    }

    private sealed class ChromeClient(Action onPageReady) : WebChromeClient
    {
        public override void OnProgressChanged(AWebView? view, int newProgress)
        {
            base.OnProgressChanged(view, newProgress);
            if (newProgress >= 100) onPageReady();
        }
    }
}
