package com.pcremote.app

import android.Manifest
import android.annotation.SuppressLint
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.ActivityInfo
import android.content.pm.PackageManager
import android.graphics.BitmapFactory
import android.graphics.Color
import android.graphics.Typeface
import android.net.Uri
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.VibrationEffect
import android.os.Vibrator
import android.os.VibratorManager
import android.provider.Settings
import android.text.Editable
import android.text.InputType
import android.text.TextWatcher
import android.view.HapticFeedbackConstants
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.View
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.ArrayAdapter
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.SeekBar
import android.widget.TextView
import android.widget.Toast
import androidx.activity.OnBackPressedCallback
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.app.ActivityCompat
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import androidx.core.content.FileProvider
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.Socket
import java.security.MessageDigest
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec
import javax.net.SocketFactory
import kotlin.concurrent.thread

class MainActivity : AppCompatActivity() {

    private data class AudioDevice(val id: String, val name: String, val active: Boolean)
    private data class WolAdapter(val name: String, val mac: String, val broadcastIp: String)
    private data class AgyPrompt(
        val id: String,
        val kind: String,
        val project: String,
        val title: String,
        val body: String,
        val summary: String,
        val options: List<String>
    )

    private class NoDelaySocketFactory : SocketFactory() {
        private val delegate = getDefault()
        private fun configure(s: Socket): Socket = s.apply { tcpNoDelay = true }
        override fun createSocket(): Socket = configure(delegate.createSocket())
        override fun createSocket(host: String, port: Int): Socket = configure(delegate.createSocket(host, port))
        override fun createSocket(host: String, port: Int, localHost: InetAddress, localPort: Int): Socket =
            configure(delegate.createSocket(host, port, localHost, localPort))
        override fun createSocket(host: InetAddress, port: Int): Socket = configure(delegate.createSocket(host, port))
        override fun createSocket(address: InetAddress, port: Int, localAddress: InetAddress, localPort: Int): Socket =
            configure(delegate.createSocket(address, port, localAddress, localPort))
    }

    private val client = OkHttpClient.Builder()
        .socketFactory(NoDelaySocketFactory())
        .connectTimeout(4, TimeUnit.SECONDS)
        .pingInterval(15, TimeUnit.SECONDS)
        .build()

    @Volatile private var webSocket: WebSocket? = null
    @Volatile private var isConnected = false
    @Volatile private var isConnecting = false
    @Volatile private var isForeground = false
    @Volatile private var activeConnectionGen = 0L
    @Volatile private var authLockedUntilMs = 0L
    @Volatile private var awaitingPinInput = false
    private var consecutiveConnectFailures = 0
    private val autoReconnectRunnable = Runnable { attemptAutoReconnect() }
    private var currentHost: String? = null
    private var currentPort: Int = 8765
    private var savedPin: String? = null
    @Volatile private var currentAuthNonce: String = ""

    private val pendingMoveX = AtomicInteger(0)
    private val pendingMoveY = AtomicInteger(0)
    private val pendingScrollX = AtomicInteger(0)
    private val pendingScrollY = AtomicInteger(0)
    private val senderLock = Object()
    @Volatile private var senderRunning = true

    @Volatile private var udpReady = false
    @Volatile private var udpToken: Long = 0L
    @Volatile private var udpPort: Int = 8766
    @Volatile private var udpAddress: InetAddress? = null
    private var udpSocket: DatagramSocket? = null
    private var wifiLock: WifiManager.WifiLock? = null

    private val mainHandler = Handler(Looper.getMainLooper())
    private lateinit var statusDot: View
    private lateinit var tvStatus: TextView
    private lateinit var touchpadView: TouchpadView
    private lateinit var etKeyboard: EditText

    private lateinit var topHeader: View
    private lateinit var bottomNav: View
    private lateinit var btnTopGHelper: Button
    private lateinit var btnTopWol: Button
    private lateinit var barPadKeyboard: View
    private lateinit var etPadKeyboard: EditText
    private lateinit var btnPadKeyboard: Button
    private lateinit var btnPadPaste: Button
    private lateinit var btnPadBksp: Button
    private lateinit var btnPadEnter: Button
    private lateinit var btnPadCloseKb: Button
    private lateinit var tvClipPreview: TextView
    private lateinit var btnClipPasteToPc: Button
    private lateinit var btnClipSendToPc: Button
    private lateinit var btnClipGetFromPc: Button
    private lateinit var tvStatCpu: TextView
    private lateinit var tvStatRam: TextView
    private lateinit var tvStatBat: TextView
    private lateinit var tvNowPlayingTitle: TextView
    private lateinit var tvNowPlayingApp: TextView
    private lateinit var barShutdownTimer: View
    private lateinit var tvShutdownTimer: TextView
    private lateinit var btnCancelShutdown: Button
    private lateinit var btnPowerLock: Button
    private lateinit var btnPowerScreenOff: Button
    private lateinit var btnPowerSleep: Button
    private lateinit var btnPowerTimer: Button
    private lateinit var btnPowerRestart: Button
    private lateinit var btnPowerShutdown: Button
    private lateinit var btnWolToggle: Button
    private lateinit var tvWolInfo: TextView
    private lateinit var wolButtonsRow: View
    private lateinit var btnWolWake: Button
    private lateinit var btnWolEdit: Button
    private lateinit var barUpdateAvailable: View
    private lateinit var tvUpdateBanner: TextView
    private lateinit var btnUpdateNow: Button
    private lateinit var btnUpdateDismiss: Button
    private lateinit var tvAppVersion: TextView
    private lateinit var btnCheckUpdate: Button
    private lateinit var barAgyAlert: View
    private lateinit var tvAgyBanner: TextView
    private lateinit var btnAgyBannerAction: Button
    private lateinit var btnAgyBannerDismiss: Button
    private lateinit var tvAgyStatus: TextView
    private lateinit var btnAgyApprovalToggle: Button
    private lateinit var viewTouchpad: View
    private lateinit var viewScreen: View
    private lateinit var viewKeyboard: View
    private lateinit var viewMedia: View
    private lateinit var viewSettings: View
    private lateinit var tabTouchpad: Button
    private lateinit var tabScreen: Button
    private lateinit var tabKeyboard: Button
    private lateinit var tabMedia: Button
    private lateinit var tabSettings: Button

    private lateinit var screenTouchView: ScreenTouchView
    private lateinit var screenIdleOverlay: View
    private lateinit var tvScreenHint: TextView
    private lateinit var btnScreenConnect: Button
    private lateinit var screenToolbar: View
    private lateinit var btnScreenDisconnect: Button
    private lateinit var btnScreenFullscreen: Button
    private lateinit var btnScreenRightClick: Button
    private lateinit var btnScreenKeyboard: Button
    private lateinit var tvScreenFps: TextView

    private val decodeExecutor = Executors.newSingleThreadExecutor()
    private val decodingFrame = AtomicBoolean(false)
    private var currentTab = 0
    @Volatile private var isScreenStreaming = false
    private var isScreenFullscreen = false
    private var fpsCounter = 0
    private var fpsLastTs = 0L
    private var switchTabFn: ((Int) -> Unit)? = null

    private lateinit var seekVolume: SeekBar
    private lateinit var tvVolume: TextView
    private lateinit var btnVolIcon: TextView
    private lateinit var btnMediaAudioOutput: Button
    private lateinit var audioDeviceContainer: LinearLayout
    private lateinit var btnAutostart: Button
    private lateinit var btnMediaGHelper: Button
    private lateinit var cardGHelper: View
    private lateinit var btnSettingsGHelper: Button
    private lateinit var btnTopBrightness: Button
    private lateinit var barMediaBrightness: View
    private lateinit var btnBrightDown: Button
    private lateinit var btnBrightUp: Button
    private lateinit var seekBrightness: SeekBar
    private lateinit var tvBrightness: TextView

    private var pcAutostartEnabled = false
    private var wolEnabled = true
    private var wolMac = ""
    private var wolBroadcast = "255.255.255.255"
    private var wolManual = false
    private var wolAdapters: List<WolAdapter> = emptyList()
    private var isPadKeyboardOpen = false
    private var clearPadPreviewFn: (() -> Unit)? = null
    private var pendingUpdateVersionName = ""
    private var pendingUpdateVersionCode = 0
    private var pendingUpdateSha256 = ""
    private var pendingUpdateSize = 0L
    private var lastPromptedUpdateKey = ""
    private var manualUpdateCheckPending = false
    @Volatile private var isDownloadingUpdate = false
    private var pendingInstallFile: File? = null
    private var agyApprovalEnabled = true
    private var activeAgyPrompt: AgyPrompt? = null
    private var activeAgyDialog: AlertDialog? = null
    private var isPollingSystemStatus = false
    private val systemStatusPollRunnable = object : Runnable {
        override fun run() {
            if (isPollingSystemStatus && isConnected && currentTab == 3) {
                sendJson(JSONObject().put("type", "get_system_status"))
                mainHandler.postDelayed(this, 3000L)
            } else {
                isPollingSystemStatus = false
            }
        }
    }
    @Volatile private var serverSupportsV12 = false
    private var currentBrightness = 50
    private var brightnessSupported = false
    @Volatile private var isUserDraggingBrightness = false
    private var lastBrightSentMs = 0L
    private var audioDevices: List<AudioDevice> = emptyList()
    @Volatile private var isUserDraggingVolume = false
    private var lastVolSentMs = 0L
    private var isMuted = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_PORTRAIT
        setContentView(R.layout.activity_main)

        topHeader = findViewById(R.id.topHeader)
        bottomNav = findViewById(R.id.bottomNav)
        btnTopGHelper = findViewById(R.id.btnTopGHelper)
        btnTopWol = findViewById(R.id.btnTopWol)
        barPadKeyboard = findViewById(R.id.barPadKeyboard)
        etPadKeyboard = findViewById(R.id.etPadKeyboard)
        btnPadKeyboard = findViewById(R.id.btnPadKeyboard)
        btnPadPaste = findViewById(R.id.btnPadPaste)
        btnPadBksp = findViewById(R.id.btnPadBksp)
        btnPadEnter = findViewById(R.id.btnPadEnter)
        btnPadCloseKb = findViewById(R.id.btnPadCloseKb)
        tvClipPreview = findViewById(R.id.tvClipPreview)
        btnClipPasteToPc = findViewById(R.id.btnClipPasteToPc)
        btnClipSendToPc = findViewById(R.id.btnClipSendToPc)
        btnClipGetFromPc = findViewById(R.id.btnClipGetFromPc)
        tvStatCpu = findViewById(R.id.tvStatCpu)
        tvStatRam = findViewById(R.id.tvStatRam)
        tvStatBat = findViewById(R.id.tvStatBat)
        tvNowPlayingTitle = findViewById(R.id.tvNowPlayingTitle)
        tvNowPlayingApp = findViewById(R.id.tvNowPlayingApp)
        barShutdownTimer = findViewById(R.id.barShutdownTimer)
        tvShutdownTimer = findViewById(R.id.tvShutdownTimer)
        btnCancelShutdown = findViewById(R.id.btnCancelShutdown)
        btnPowerLock = findViewById(R.id.btnPowerLock)
        btnPowerScreenOff = findViewById(R.id.btnPowerScreenOff)
        btnPowerSleep = findViewById(R.id.btnPowerSleep)
        btnPowerTimer = findViewById(R.id.btnPowerTimer)
        btnPowerRestart = findViewById(R.id.btnPowerRestart)
        btnPowerShutdown = findViewById(R.id.btnPowerShutdown)
        btnWolToggle = findViewById(R.id.btnWolToggle)
        tvWolInfo = findViewById(R.id.tvWolInfo)
        wolButtonsRow = findViewById(R.id.wolButtonsRow)
        btnWolWake = findViewById(R.id.btnWolWake)
        btnWolEdit = findViewById(R.id.btnWolEdit)
        barUpdateAvailable = findViewById(R.id.barUpdateAvailable)
        tvUpdateBanner = findViewById(R.id.tvUpdateBanner)
        btnUpdateNow = findViewById(R.id.btnUpdateNow)
        btnUpdateDismiss = findViewById(R.id.btnUpdateDismiss)
        tvAppVersion = findViewById(R.id.tvAppVersion)
        btnCheckUpdate = findViewById(R.id.btnCheckUpdate)
        barAgyAlert = findViewById(R.id.barAgyAlert)
        tvAgyBanner = findViewById(R.id.tvAgyBanner)
        btnAgyBannerAction = findViewById(R.id.btnAgyBannerAction)
        btnAgyBannerDismiss = findViewById(R.id.btnAgyBannerDismiss)
        tvAgyStatus = findViewById(R.id.tvAgyStatus)
        btnAgyApprovalToggle = findViewById(R.id.btnAgyApprovalToggle)
        statusDot = findViewById(R.id.statusDot)
        tvStatus = findViewById(R.id.tvStatus)
        touchpadView = findViewById(R.id.touchpadView)
        etKeyboard = findViewById(R.id.etKeyboard)

        viewTouchpad = findViewById(R.id.viewTouchpad)
        viewScreen = findViewById(R.id.viewScreen)
        viewKeyboard = findViewById(R.id.viewKeyboard)
        viewMedia = findViewById(R.id.viewMedia)
        viewSettings = findViewById(R.id.viewSettings)
        tabTouchpad = findViewById(R.id.tabTouchpad)
        tabScreen = findViewById(R.id.tabScreen)
        tabKeyboard = findViewById(R.id.tabKeyboard)
        tabMedia = findViewById(R.id.tabMedia)
        tabSettings = findViewById(R.id.tabSettings)

        screenTouchView = findViewById(R.id.screenTouchView)
        screenIdleOverlay = findViewById(R.id.screenIdleOverlay)
        tvScreenHint = findViewById(R.id.tvScreenHint)
        btnScreenConnect = findViewById(R.id.btnScreenConnect)
        screenToolbar = findViewById(R.id.screenToolbar)
        btnScreenDisconnect = findViewById(R.id.btnScreenDisconnect)
        btnScreenFullscreen = findViewById(R.id.btnScreenFullscreen)
        btnScreenRightClick = findViewById(R.id.btnScreenRightClick)
        btnScreenKeyboard = findViewById(R.id.btnScreenKeyboard)
        tvScreenFps = findViewById(R.id.tvScreenFps)

        seekVolume = findViewById(R.id.seekVolume)
        tvVolume = findViewById(R.id.tvVolume)
        btnVolIcon = findViewById(R.id.btnVolIcon)
        btnMediaAudioOutput = findViewById(R.id.btnMediaAudioOutput)
        audioDeviceContainer = findViewById(R.id.audioDeviceContainer)
        btnAutostart = findViewById(R.id.btnAutostart)
        btnMediaGHelper = findViewById(R.id.btnMediaGHelper)
        cardGHelper = findViewById(R.id.cardGHelper)
        btnSettingsGHelper = findViewById(R.id.btnSettingsGHelper)
        btnTopBrightness = findViewById(R.id.btnTopBrightness)
        barMediaBrightness = findViewById(R.id.barMediaBrightness)
        btnBrightDown = findViewById(R.id.btnBrightDown)
        btnBrightUp = findViewById(R.id.btnBrightUp)
        seekBrightness = findViewById(R.id.seekBrightness)
        tvBrightness = findViewById(R.id.tvBrightness)

        val prefs = getSharedPreferences("pc_remote", Context.MODE_PRIVATE)
        currentHost = prefs.getString("host", null)
        currentPort = prefs.getInt("port", 8765)
        savedPin = prefs.getString("pin", null)
        val savedSens = prefs.getFloat("sens", 1.6f)
        wolEnabled = prefs.getBoolean("wol_enabled", true)
        wolMac = prefs.getString("wol_mac", "") ?: ""
        wolBroadcast = prefs.getString("wol_broadcast", "255.255.255.255") ?: "255.255.255.255"
        wolManual = prefs.getBoolean("wol_manual", false)

        setupTabs()
        setupTouchpad(savedSens)
        setupPadKeyboard()
        setupScreenView()
        setupVolumeBar()
        setupKeyboard()
        setupClipboard()
        setupMedia()
        setupLauncher()
        setupPower()
        setupBrightness()
        setupSettings(savedSens, prefs)
        setupWol(prefs)
        setupOtaUpdates()
        setupAgyBridge()
        setupBackNavigation()
        startInputSender()

        findViewById<View>(R.id.btnConnectBar).setOnClickListener { showConnectDialog() }

        if (!currentHost.isNullOrEmpty()) {
            connect(currentHost!!, currentPort)
        } else {
            discoverAndAutoConnect()
        }
    }

    private fun setupTabs() {
        fun selectTab(which: Int) {
            val prevTab = currentTab
            currentTab = which

            if (prevTab == 0 && which != 0 && isPadKeyboardOpen) {
                setPadKeyboardOpen(false)
            }
            if (prevTab == 1 && which != 1) {
                stopScreenStream()
            }

            val views = listOf(viewTouchpad, viewScreen, viewKeyboard, viewMedia, viewSettings)
            views.forEachIndexed { i, v ->
                if (i == which) {
                    if (v.visibility != View.VISIBLE) {
                        v.alpha = 0.86f
                        v.visibility = View.VISIBLE
                        v.animate().alpha(1f).setDuration(140L).start()
                    }
                } else {
                    v.animate().cancel()
                    v.visibility = View.GONE
                    v.alpha = 1f
                }
            }

            val tabs = listOf(tabTouchpad, tabScreen, tabKeyboard, tabMedia, tabSettings)
            tabs.forEachIndexed { i, btn ->
                btn.backgroundTintList = null
                if (i == which) {
                    btn.setBackgroundResource(R.drawable.tab_active_bg)
                    btn.setTextColor(Color.WHITE)
                    btn.setTypeface(null, Typeface.BOLD)
                } else {
                    btn.setBackgroundResource(R.drawable.tab_inactive_bg)
                    btn.setTextColor(Color.parseColor("#94A3B8"))
                    btn.setTypeface(null, Typeface.NORMAL)
                }
            }

            if (which == 3 && isConnected) {
                startSystemStatusPolling()
            } else {
                stopSystemStatusPolling()
            }

            if (which == 2) {
                etKeyboard.requestFocus()
                val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
                imm.showSoftInput(etKeyboard, InputMethodManager.SHOW_IMPLICIT)
            } else if ((which == 3 || which == 4) && isConnected) {
                sendJson(JSONObject().put("type", "get_audio"))
                sendJson(JSONObject().put("type", "get_ghelper"))
                if (which == 3) {
                    sendJson(JSONObject().put("type", "get_brightness"))
                    sendJson(JSONObject().put("type", "get_system_status"))
                    sendJson(JSONObject().put("type", "get_power_state"))
                } else {
                    sendJson(JSONObject().put("type", "get_pc_settings"))
                }
            }
        }

        switchTabFn = ::selectTab
        tabTouchpad.setOnClickListener { selectTab(0) }
        tabScreen.setOnClickListener { selectTab(1) }
        tabKeyboard.setOnClickListener { selectTab(2) }
        tabMedia.setOnClickListener { selectTab(3) }
        tabSettings.setOnClickListener { selectTab(4) }
    }

    private fun startScreenStream() {
        if (!isConnected) {
            screenIdleOverlay.visibility = View.VISIBLE
            btnScreenConnect.visibility = View.VISIBLE
            tvScreenHint.text = "Once PC'ye baglanin."
            return
        }
        if (!serverSupportsV12) {
            screenIdleOverlay.visibility = View.VISIBLE
            btnScreenConnect.visibility = View.VISIBLE
            tvScreenHint.text = "PC'deki PcRemote.exe eski surum!\nSaat yanindan eski uygulamayi kapatip\nyeni PcRemote.exe'yi calistirin."
            return
        }
        isScreenStreaming = true
        screenIdleOverlay.visibility = View.VISIBLE
        btnScreenConnect.visibility = View.GONE
        tvScreenHint.text = "Ekrana baglaniliyor..."
        screenToolbar.visibility = View.VISIBLE
        fpsCounter = 0
        fpsLastTs = System.currentTimeMillis()
        tvScreenFps.text = "-- fps"
        sendJson(
            JSONObject()
                .put("type", "screen_start")
                .put("maxWidth", 1280)
                .put("quality", 55)
                .put("fps", 25)
        )
    }

    private fun stopScreenStream() {
        val wasStreaming = isScreenStreaming
        isScreenStreaming = false
        if (wasStreaming && isConnected) {
            sendJson(JSONObject().put("type", "screen_stop"))
        }
        screenTouchView.clearFrame()
        screenToolbar.visibility = View.GONE
        screenIdleOverlay.visibility = View.VISIBLE
        btnScreenConnect.visibility = View.VISIBLE
        tvScreenHint.text = "Ekran yansitma kapali (kaynak tuketmez)\nDokun: Sol Tik • Basili tut: Sag Tik\nSurukle: Tasima • 2 parmak: Scroll"
        tvScreenFps.text = "-- fps"
        if (isScreenFullscreen) setScreenFullscreen(false)
    }

    private fun setScreenFullscreen(fullscreen: Boolean) {
        isScreenFullscreen = fullscreen
        topHeader.visibility = if (fullscreen) View.GONE else View.VISIBLE
        bottomNav.visibility = if (fullscreen) View.GONE else View.VISIBLE
        btnScreenFullscreen.text = if (fullscreen) "⛶ Dikey" else "⛶ Yatay"
        requestedOrientation = if (fullscreen) {
            ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
        } else {
            ActivityInfo.SCREEN_ORIENTATION_PORTRAIT
        }

        WindowCompat.setDecorFitsSystemWindows(window, !fullscreen)
        val controller = WindowInsetsControllerCompat(window, window.decorView)
        if (fullscreen) {
            controller.hide(WindowInsetsCompat.Type.systemBars())
            controller.systemBarsBehavior =
                WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        } else {
            controller.show(WindowInsetsCompat.Type.systemBars())
        }
    }

    private fun setupScreenView() {
        screenTouchView.onTouchAction = { nx, ny, action ->
            sendJson(
                JSONObject()
                    .put("type", "touch_abs")
                    .put("x", nx.toDouble())
                    .put("y", ny.toDouble())
                    .put("action", action)
            )
        }

        screenTouchView.onAbsMove = { nx, ny ->
            val ax = (nx * 65535f).toInt().coerceIn(0, 65535)
            val ay = (ny * 65535f).toInt().coerceIn(0, 65535)
            webSocket?.send(
                ByteString.of(
                    3.toByte(),
                    (ax shr 8).toByte(),
                    ax.toByte(),
                    (ay shr 8).toByte(),
                    ay.toByte()
                )
            )
        }

        screenTouchView.onScroll = { dx, dy -> enqueueScroll(dx, dy) }

        screenTouchView.onRightClickModeConsumed = {
            btnScreenRightClick.backgroundTintList = null
        }

        btnScreenConnect.setOnClickListener {
            startScreenStream()
        }

        btnScreenDisconnect.setOnClickListener {
            stopScreenStream()
        }

        btnScreenFullscreen.setOnClickListener {
            setScreenFullscreen(!isScreenFullscreen)
        }

        btnScreenRightClick.setOnClickListener {
            val next = !screenTouchView.rightClickMode
            screenTouchView.rightClickMode = next
            btnScreenRightClick.backgroundTintList = if (next) {
                android.content.res.ColorStateList.valueOf(Color.parseColor("#3B82F6"))
            } else {
                null
            }
        }

        btnScreenKeyboard.setOnClickListener {
            switchTabFn?.invoke(2)
        }
    }

    @SuppressLint("ClickableViewAccessibility")
    private fun setupTouchpad(initialSens: Float) {
        touchpadView.sensitivity = initialSens
        touchpadView.onMove = { dx, dy -> enqueueMove(dx, dy) }
        touchpadView.onScroll = { dx, dy -> enqueueScroll(dx, dy) }
        touchpadView.onMouseButton = { btn, act ->
            sendJson(JSONObject().put("type", "mouse").put("button", btn).put("action", act))
        }

        fun bindMouseBtn(id: Int, button: String) {
            findViewById<Button>(id).setOnTouchListener { v, ev ->
                when (ev.actionMasked) {
                    MotionEvent.ACTION_DOWN -> {
                        v.isPressed = true
                        sendJson(JSONObject().put("type", "mouse").put("button", button).put("action", "down"))
                        true
                    }
                    MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                        v.isPressed = false
                        sendJson(JSONObject().put("type", "mouse").put("button", button).put("action", "up"))
                        true
                    }
                    else -> false
                }
            }
        }
        bindMouseBtn(R.id.btnLeftClick, "left")
        bindMouseBtn(R.id.btnMiddleClick, "middle")
        bindMouseBtn(R.id.btnRightClick, "right")
    }

    private fun setupVolumeBar() {
        btnVolIcon.setOnClickListener {
            sendJson(JSONObject().put("type", "toggle_mute"))
        }

        seekVolume.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(sb: SeekBar?, progress: Int, fromUser: Boolean) {
                if (!fromUser) return
                tvVolume.text = "$progress%"
                val now = System.currentTimeMillis()
                if (now - lastVolSentMs >= 30L) {
                    lastVolSentMs = now
                    sendJson(JSONObject().put("type", "set_volume").put("level", progress))
                }
            }

            override fun onStartTrackingTouch(sb: SeekBar?) {
                isUserDraggingVolume = true
            }

            override fun onStopTrackingTouch(sb: SeekBar?) {
                isUserDraggingVolume = false
                if (sb != null) {
                    tvVolume.text = "${sb.progress}%"
                    sendJson(JSONObject().put("type", "set_volume").put("level", sb.progress))
                }
            }
        })
    }

    private fun setupSettings(initialSens: Float, prefs: android.content.SharedPreferences) {
        val seekSens = findViewById<SeekBar>(R.id.seekSens)
        val tvSens = findViewById<TextView>(R.id.tvSens)
        seekSens.progress = ((initialSens - 0.5f) * 10f).toInt().coerceIn(0, 30)
        tvSens.text = String.format("%.1fx", initialSens)

        seekSens.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(sb: SeekBar?, progress: Int, fromUser: Boolean) {
                val sens = 0.5f + progress * 0.1f
                touchpadView.sensitivity = sens
                tvSens.text = String.format("%.1fx", sens)
            }
            override fun onStartTrackingTouch(sb: SeekBar?) {}
            override fun onStopTrackingTouch(sb: SeekBar?) {
                prefs.edit().putFloat("sens", touchpadView.sensitivity).apply()
            }
        })

        findViewById<Button>(R.id.btnRefreshAudio).setOnClickListener {
            sendJson(JSONObject().put("type", "get_audio"))
        }

        findViewById<Button>(R.id.btnSettingsConnect).setOnClickListener {
            showConnectDialog()
        }

        btnAutostart.setOnClickListener {
            sendJson(JSONObject().put("type", "set_autostart").put("enabled", !pcAutostartEnabled))
        }

        fun cycleGHelper() {
            btnTopGHelper.text = "⚡ ..."
            sendJson(JSONObject().put("type", "cycle_ghelper_mode"))
        }

        btnMediaGHelper.setOnClickListener { cycleGHelper() }
        btnSettingsGHelper.setOnClickListener { cycleGHelper() }
        btnTopGHelper.setOnClickListener { cycleGHelper() }

        btnMediaAudioOutput.setOnClickListener {
            showAudioOutputDialog()
        }
    }

    private fun setupBrightness() {
        btnBrightDown.setOnClickListener {
            sendJson(JSONObject().put("type", "step_brightness").put("delta", -10))
        }
        btnBrightUp.setOnClickListener {
            sendJson(JSONObject().put("type", "step_brightness").put("delta", 10))
        }
        btnTopBrightness.setOnClickListener {
            showBrightnessDialog()
        }

        seekBrightness.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(sb: SeekBar?, progress: Int, fromUser: Boolean) {
                if (!fromUser) return
                currentBrightness = progress
                tvBrightness.text = "$progress%"
                btnTopBrightness.text = "☀ $progress%"
                val now = System.currentTimeMillis()
                if (now - lastBrightSentMs >= 60L) {
                    lastBrightSentMs = now
                    sendJson(JSONObject().put("type", "set_brightness").put("level", progress))
                }
            }

            override fun onStartTrackingTouch(sb: SeekBar?) {
                isUserDraggingBrightness = true
            }

            override fun onStopTrackingTouch(sb: SeekBar?) {
                isUserDraggingBrightness = false
                if (sb != null) {
                    currentBrightness = sb.progress
                    tvBrightness.text = "${sb.progress}%"
                    btnTopBrightness.text = "☀ ${sb.progress}%"
                    sendJson(JSONObject().put("type", "set_brightness").put("level", sb.progress))
                }
            }
        })
    }

    private fun showBrightnessDialog() {
        val density = resources.displayMetrics.density
        val pad = (16 * density).toInt()
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, pad, pad, (8 * density).toInt())
        }

        val tvVal = TextView(this).apply {
            text = "Parlaklik: $currentBrightness%"
            textSize = 15f
            setPadding(0, 0, 0, (10 * density).toInt())
        }

        val row = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = android.view.Gravity.CENTER_VERTICAL
        }

        val sb = SeekBar(this).apply {
            max = 100
            progress = currentBrightness
            layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
        }

        val btnMinus = Button(this).apply {
            text = "-10%"
            isAllCaps = false
            setOnClickListener {
                val v = (sb.progress - 10).coerceIn(0, 100)
                sb.progress = v
                tvVal.text = "Parlaklik: $v%"
                sendJson(JSONObject().put("type", "set_brightness").put("level", v))
            }
        }
        val btnPlus = Button(this).apply {
            text = "+10%"
            isAllCaps = false
            setOnClickListener {
                val v = (sb.progress + 10).coerceIn(0, 100)
                sb.progress = v
                tvVal.text = "Parlaklik: $v%"
                sendJson(JSONObject().put("type", "set_brightness").put("level", v))
            }
        }

        sb.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(s: SeekBar?, progress: Int, fromUser: Boolean) {
                if (!fromUser) return
                tvVal.text = "Parlaklik: $progress%"
                val now = System.currentTimeMillis()
                if (now - lastBrightSentMs >= 60L) {
                    lastBrightSentMs = now
                    sendJson(JSONObject().put("type", "set_brightness").put("level", progress))
                }
            }
            override fun onStartTrackingTouch(s: SeekBar?) { isUserDraggingBrightness = true }
            override fun onStopTrackingTouch(s: SeekBar?) {
                isUserDraggingBrightness = false
                if (s != null) {
                    sendJson(JSONObject().put("type", "set_brightness").put("level", s.progress))
                }
            }
        })

        row.addView(btnMinus)
        row.addView(sb)
        row.addView(btnPlus)

        val presets = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            setPadding(0, (12 * density).toInt(), 0, 0)
        }
        listOf("Gece 15%" to 15, "Orta 50%" to 50, "Tam 100%" to 100).forEach { (label, level) ->
            val pBtn = Button(this).apply {
                text = label
                isAllCaps = false
                layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
                setOnClickListener {
                    sb.progress = level
                    tvVal.text = "Parlaklik: $level%"
                    sendJson(JSONObject().put("type", "set_brightness").put("level", level))
                }
            }
            presets.addView(pBtn)
        }

        root.addView(tvVal)
        root.addView(row)
        root.addView(presets)

        AlertDialog.Builder(this)
            .setTitle("Ekran Parlakligi")
            .setView(root)
            .setPositiveButton("Kapat", null)
            .show()
    }

    private fun updateBrightnessUi(supported: Boolean, level: Int) {
        brightnessSupported = supported
        val vis = if (supported) View.VISIBLE else View.GONE
        btnTopBrightness.visibility = vis
        barMediaBrightness.visibility = vis
        if (!supported) return

        val clamped = level.coerceIn(0, 100)
        currentBrightness = clamped
        btnTopBrightness.text = "☀ $clamped%"
        if (!isUserDraggingBrightness) {
            seekBrightness.progress = clamped
            tvBrightness.text = "$clamped%"
        }
    }

    private fun updateGHelperUi(installed: Boolean, modeId: Int, modeName: String) {
        val vis = if (installed) View.VISIBLE else View.GONE
        btnTopGHelper.visibility = vis
        btnMediaGHelper.visibility = vis
        cardGHelper.visibility = vis
        if (!installed) return

        val label = if (modeName.isNotEmpty()) modeName else "Mod $modeId"
        btnTopGHelper.text = "⚡ $label"
        btnMediaGHelper.text = "⚡ G-Helper: $label (Degistir)"
        btnSettingsGHelper.text = "⚡ Mod Degistir: $label"

        val tintColor = when (modeId) {
            2 -> "#16A34A"
            0 -> "#2563EB"
            1 -> "#DC2626"
            else -> "#7C3AED"
        }
        val tint = android.content.res.ColorStateList.valueOf(Color.parseColor(tintColor))
        btnTopGHelper.backgroundTintList = tint
        btnMediaGHelper.backgroundTintList = tint
        btnSettingsGHelper.backgroundTintList = tint
    }

    private fun updateAutostartUi(enabled: Boolean) {
        pcAutostartEnabled = enabled
        btnAutostart.backgroundTintList = null
        if (enabled) {
            btnAutostart.text = "✓ PC Açılınca Başlat: Açık"
            btnAutostart.setBackgroundResource(R.drawable.btn_primary_bg)
            btnAutostart.setTextColor(Color.WHITE)
        } else {
            btnAutostart.text = "PC Açılınca Başlat: Kapalı"
            btnAutostart.setBackgroundResource(R.drawable.btn_bg)
            btnAutostart.setTextColor(Color.parseColor("#F1F5F9"))
        }
    }

    private fun showAudioOutputDialog() {
        if (audioDevices.isEmpty()) {
            sendJson(JSONObject().put("type", "get_audio"))
            AlertDialog.Builder(this)
                .setTitle("Ses Cikisi")
                .setMessage("Ses cihazlari henuz yuklenmedi. PC bagliysa tekrar deneyin.")
                .setPositiveButton("Tamam", null)
                .show()
            return
        }

        val labels = audioDevices.map { if (it.active) "✓ ${it.name}" else it.name }.toTypedArray()
        AlertDialog.Builder(this)
            .setTitle("Ses Cikisi Sec")
            .setItems(labels) { _, which ->
                val dev = audioDevices[which]
                sendJson(JSONObject().put("type", "set_audio_device").put("id", dev.id))
            }
            .setNeutralButton("Yenile") { _, _ ->
                sendJson(JSONObject().put("type", "get_audio"))
            }
            .setNegativeButton("Iptal", null)
            .show()
    }

    private fun handleAudioState(msg: JSONObject) {
        val vol = msg.optInt("volume", 50).coerceIn(0, 100)
        val muted = msg.optBoolean("muted", false)
        val arr = msg.optJSONArray("devices")
        val list = mutableListOf<AudioDevice>()
        if (arr != null) {
            for (i in 0 until arr.length()) {
                val item = arr.optJSONObject(i) ?: continue
                list.add(
                    AudioDevice(
                        id = item.optString("id"),
                        name = item.optString("name"),
                        active = item.optBoolean("active")
                    )
                )
            }
        }

        runOnUiThread {
            isMuted = muted
            btnVolIcon.text = if (muted || vol == 0) "🔇" else if (vol < 50) "🔉" else "🔊"
            if (!isUserDraggingVolume) {
                seekVolume.progress = vol
                tvVolume.text = "$vol%"
            }

            audioDevices = list
            val activeDev = list.firstOrNull { it.active }
            btnMediaAudioOutput.text = "🔊 ${activeDev?.name ?: "Ses Cikisi Bulunamadi"}"

            audioDeviceContainer.removeAllViews()
            if (list.isEmpty()) {
                val emptyTv = TextView(this).apply {
                    text = "Ses cihazi bulunamadi (PC bagli degil)"
                    setTextColor(Color.parseColor("#94A3B8"))
                    textSize = 13f
                }
                audioDeviceContainer.addView(emptyTv)
            } else {
                val density = resources.displayMetrics.density
                list.forEachIndexed { idx, dev ->
                    val btn = Button(this).apply {
                        text = if (dev.active) "✓ ${dev.name}" else dev.name
                        isAllCaps = false
                        textSize = 13f
                        maxLines = 1
                        ellipsize = android.text.TextUtils.TruncateAt.END
                        setTextColor(Color.WHITE)
                        setBackgroundResource(if (dev.active) R.drawable.btn_primary_bg else R.drawable.btn_bg)
                        backgroundTintList = null
                        val lp = LinearLayout.LayoutParams(
                            LinearLayout.LayoutParams.MATCH_PARENT,
                            (44 * density).toInt()
                        )
                        if (idx > 0) lp.topMargin = (8 * density).toInt()
                        layoutParams = lp
                        setOnClickListener {
                            sendJson(JSONObject().put("type", "set_audio_device").put("id", dev.id))
                        }
                    }
                    audioDeviceContainer.addView(btn)
                }
            }
        }
    }

    private fun bindLiveTypingInput(editText: EditText, maxLen: Int): () -> Unit {
        var prevText = ""
        val clearSafely = {
            prevText = ""
            editText.text.clear()
        }

        editText.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) {}
            override fun afterTextChanged(s: Editable?) {
                val curr = s?.toString() ?: ""
                var common = 0
                val minLen = minOf(prevText.length, curr.length)
                while (common < minLen && prevText[common] == curr[common]) common++

                val deleted = prevText.length - common
                val added = curr.substring(common)
                repeat(deleted) { sendKey("backspace") }
                if (added.isNotEmpty()) {
                    sendJson(JSONObject().put("type", "text").put("text", added))
                }
                prevText = curr
                if (curr.length > maxLen) {
                    clearSafely()
                }
            }
        })

        editText.setOnKeyListener { _, keyCode, event ->
            if (event.action == KeyEvent.ACTION_DOWN) {
                if (keyCode == KeyEvent.KEYCODE_DEL && editText.text.isEmpty()) {
                    sendKey("backspace")
                    return@setOnKeyListener true
                }
                if (keyCode == KeyEvent.KEYCODE_ENTER) {
                    sendKey("enter")
                    clearSafely()
                    return@setOnKeyListener true
                }
            }
            false
        }

        editText.setOnEditorActionListener { _, actionId, event ->
            if (actionId == EditorInfo.IME_ACTION_SEND ||
                actionId == EditorInfo.IME_ACTION_DONE ||
                (actionId == EditorInfo.IME_NULL && event?.action == KeyEvent.ACTION_DOWN)
            ) {
                sendKey("enter")
                clearSafely()
                true
            } else {
                false
            }
        }

        return clearSafely
    }

    private fun setPadKeyboardOpen(open: Boolean) {
        isPadKeyboardOpen = open
        barPadKeyboard.visibility = if (open) View.VISIBLE else View.GONE
        btnPadKeyboard.backgroundTintList = null
        if (open) {
            btnPadKeyboard.setBackgroundResource(R.drawable.tab_active_bg)
            btnPadKeyboard.setTextColor(Color.WHITE)
            etPadKeyboard.requestFocus()
            val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
            imm.showSoftInput(etPadKeyboard, InputMethodManager.SHOW_IMPLICIT)
        } else {
            btnPadKeyboard.setBackgroundResource(R.drawable.pill_bg)
            btnPadKeyboard.setTextColor(Color.parseColor("#F1F5F9"))
            clearPadPreviewFn?.invoke()
            val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
            imm.hideSoftInputFromWindow(etPadKeyboard.windowToken, 0)
        }
    }

    @SuppressLint("ClickableViewAccessibility")
    private fun setupPadKeyboard() {
        clearPadPreviewFn = bindLiveTypingInput(etPadKeyboard, 120)

        btnPadKeyboard.setOnClickListener {
            setPadKeyboardOpen(!isPadKeyboardOpen)
        }
        btnPadCloseKb.setOnClickListener {
            setPadKeyboardOpen(false)
        }
        btnPadEnter.setOnClickListener {
            sendKey("enter")
            clearPadPreviewFn?.invoke()
        }

        fun doPadBackspace() {
            val editable = etPadKeyboard.text
            if (editable != null && editable.isNotEmpty()) {
                val sel = etPadKeyboard.selectionStart
                val idx = if (sel > 0 && sel <= editable.length) sel - 1 else editable.length - 1
                editable.delete(idx, idx + 1)
            } else {
                sendKey("backspace")
            }
        }

        var repeating = false
        val repeatRunnable = object : Runnable {
            override fun run() {
                if (repeating) {
                    doPadBackspace()
                    mainHandler.postDelayed(this, 85)
                }
            }
        }
        btnPadBksp.setOnTouchListener { v, ev ->
            when (ev.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    v.isPressed = true
                    repeating = true
                    doPadBackspace()
                    mainHandler.postDelayed(repeatRunnable, 340)
                    true
                }
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    v.isPressed = false
                    repeating = false
                    mainHandler.removeCallbacks(repeatRunnable)
                    true
                }
                else -> false
            }
        }
    }

    private fun parseMacBytes(mac: String): ByteArray? {
        val hex = mac.replace(":", "").replace("-", "").replace(" ", "").uppercase()
        if (hex.length != 12) return null
        return try {
            ByteArray(6) { i -> hex.substring(i * 2, i * 2 + 2).toInt(16).toByte() }
        } catch (_: Exception) {
            null
        }
    }

    private fun isAllowedWolTarget(addr: InetAddress): Boolean {
        return addr.hostAddress == "255.255.255.255" || isLocalInetAddress(addr)
    }

    private fun updateTopWolVisibility() {
        val show = wolEnabled && !isConnected && parseMacBytes(wolMac) != null
        btnTopWol.visibility = if (show) View.VISIBLE else View.GONE
    }

    private fun hapticTap(view: View) {
        view.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
    }

    private fun setupBackNavigation() {
        onBackPressedDispatcher.addCallback(this, object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() {
                when {
                    isScreenFullscreen -> setScreenFullscreen(false)
                    isPadKeyboardOpen -> setPadKeyboardOpen(false)
                    currentTab != 0 -> switchTabFn?.invoke(0)
                    else -> {
                        isEnabled = false
                        onBackPressedDispatcher.onBackPressed()
                    }
                }
            }
        })
    }

    private fun startSystemStatusPolling() {
        if (isPollingSystemStatus) return
        isPollingSystemStatus = true
        mainHandler.removeCallbacks(systemStatusPollRunnable)
        mainHandler.post(systemStatusPollRunnable)
    }

    private fun stopSystemStatusPolling() {
        isPollingSystemStatus = false
        mainHandler.removeCallbacks(systemStatusPollRunnable)
    }

    private fun getPhoneClipboardText(): String {
        return try {
            val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
            val clip = cm.primaryClip
            if (clip != null && clip.itemCount > 0) {
                clip.getItemAt(0).coerceToText(this)?.toString() ?: ""
            } else {
                ""
            }
        } catch (_: Exception) {
            ""
        }
    }

    private fun sendPhoneClipboard(paste: Boolean, view: View) {
        hapticTap(view)
        if (!isConnected) {
            Toast.makeText(this, "Önce PC'ye bağlanın", Toast.LENGTH_SHORT).show()
            return
        }
        val text = getPhoneClipboardText()
        if (text.isEmpty()) {
            Toast.makeText(this, "Telefon panosu boş", Toast.LENGTH_SHORT).show()
            return
        }
        tvClipPreview.text = "Gönderildi: ${text.replace('\n', ' ').take(60)}"
        sendJson(
            JSONObject()
                .put("type", "clipboard_set")
                .put("text", text)
                .put("paste", paste)
        )
    }

    private fun setupClipboard() {
        btnPadPaste.setOnClickListener { sendPhoneClipboard(paste = true, view = it) }
        btnClipPasteToPc.setOnClickListener { sendPhoneClipboard(paste = true, view = it) }
        btnClipSendToPc.setOnClickListener { sendPhoneClipboard(paste = false, view = it) }
        btnClipGetFromPc.setOnClickListener {
            hapticTap(it)
            if (!isConnected) {
                Toast.makeText(this, "Önce PC'ye bağlanın", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            sendJson(JSONObject().put("type", "clipboard_get"))
        }
    }

    private fun setupLauncher() {
        val mapping = listOf(
            R.id.launchSteam to "steam",
            R.id.launchDiscord to "discord",
            R.id.launchYtMusic to "ytmusic",
            R.id.launchBrowser to "browser",
            R.id.launchYoutube to "youtube",
            R.id.launchNetflix to "netflix",
            R.id.launchTaskmgr to "taskmgr",
            R.id.launchGHelper to "ghelper",
            R.id.macroDesktop to "show_desktop",
            R.id.macroScreenshot to "screenshot",
            R.id.macroMonitor to "move_monitor",
            R.id.macroAltF4 to "alt_f4"
        )
        mapping.forEach { (btnId, appId) ->
            findViewById<Button>(btnId).setOnClickListener {
                hapticTap(it)
                if (!isConnected) {
                    Toast.makeText(this, "Önce PC'ye bağlanın", Toast.LENGTH_SHORT).show()
                    return@setOnClickListener
                }
                sendJson(JSONObject().put("type", "launch_app").put("id", appId))
            }
        }
    }

    private fun sendPowerCommand(action: String, delayMinutes: Int = 0) {
        if (!isConnected) {
            Toast.makeText(this, "Önce PC'ye bağlanın", Toast.LENGTH_SHORT).show()
            return
        }
        sendJson(
            JSONObject()
                .put("type", "power")
                .put("action", action)
                .put("delayMinutes", delayMinutes)
        )
    }

    private fun updateShutdownTimerUi(remainingSec: Int) {
        if (remainingSec > 0) {
            val mins = ((remainingSec + 59) / 60).coerceAtLeast(1)
            tvShutdownTimer.text = "⏱ Kapatma: $mins dk kaldı"
            barShutdownTimer.visibility = View.VISIBLE
        } else {
            barShutdownTimer.visibility = View.GONE
        }
    }

    private fun setupPower() {
        btnPowerLock.setOnClickListener {
            hapticTap(it)
            sendPowerCommand("lock")
        }
        btnPowerScreenOff.setOnClickListener {
            hapticTap(it)
            sendPowerCommand("screen_off")
        }
        btnPowerSleep.setOnClickListener {
            hapticTap(it)
            AlertDialog.Builder(this)
                .setTitle("PC Uyku Modu")
                .setMessage("Bilgisayar uyku moduna alınsın mı?")
                .setPositiveButton("Uyut") { _, _ -> sendPowerCommand("sleep") }
                .setNegativeButton("İptal", null)
                .show()
        }
        btnPowerRestart.setOnClickListener {
            hapticTap(it)
            AlertDialog.Builder(this)
                .setTitle("Yeniden Başlat")
                .setMessage("Bilgisayar yeniden başlatılsın mı?")
                .setPositiveButton("Yeniden Başlat") { _, _ -> sendPowerCommand("restart") }
                .setNegativeButton("İptal", null)
                .show()
        }
        btnPowerShutdown.setOnClickListener {
            hapticTap(it)
            AlertDialog.Builder(this)
                .setTitle("Bilgisayarı Kapat")
                .setMessage("Bilgisayar hemen kapatılsın mı?")
                .setPositiveButton("Kapat") { _, _ -> sendPowerCommand("shutdown", 0) }
                .setNegativeButton("İptal", null)
                .show()
        }
        btnPowerTimer.setOnClickListener {
            hapticTap(it)
            val options = arrayOf("15 dakika", "30 dakika", "45 dakika", "60 dakika", "90 dakika", "120 dakika")
            val minutes = intArrayOf(15, 30, 45, 60, 90, 120)
            AlertDialog.Builder(this)
                .setTitle("Zamanlı Kapatma")
                .setItems(options) { _, which ->
                    sendPowerCommand("shutdown", minutes[which])
                }
                .setNegativeButton("İptal", null)
                .show()
        }
        btnCancelShutdown.setOnClickListener {
            hapticTap(it)
            sendPowerCommand("cancel_shutdown")
        }
    }

    private fun handleSystemStatus(msg: JSONObject) {
        val cpu = msg.optInt("cpu", 0).coerceIn(0, 100)
        val ramPct = msg.optInt("ramPercent", 0).coerceIn(0, 100)
        val ramUsed = msg.optDouble("ramUsedGb", 0.0)
        val ramTotal = msg.optDouble("ramTotalGb", 0.0)
        val bat = msg.optInt("battery", -1)
        val charging = msg.optBoolean("charging", false)
        val mediaTitle = msg.optString("mediaTitle", "")
        val mediaApp = msg.optString("mediaApp", "")
        val shutdownSec = msg.optInt("shutdownRemainingSec", 0)

        runOnUiThread {
            tvStatCpu.text = "CPU $cpu%"
            tvStatRam.text = if (ramTotal > 0.0) {
                String.format("RAM %d%% (%.0f/%.0f GB)", ramPct, ramUsed, ramTotal)
            } else {
                "RAM $ramPct%"
            }
            if (bat >= 0) {
                tvStatBat.visibility = View.VISIBLE
                tvStatBat.text = if (charging) "⚡ $bat%" else "🔋 $bat%"
            } else {
                tvStatBat.visibility = View.GONE
            }

            if (mediaTitle.isNotEmpty()) {
                tvNowPlayingTitle.text = mediaTitle
                tvNowPlayingTitle.setTextColor(Color.parseColor("#F1F5F9"))
                if (mediaApp.isNotEmpty()) {
                    tvNowPlayingApp.text = mediaApp
                    tvNowPlayingApp.visibility = View.VISIBLE
                } else {
                    tvNowPlayingApp.visibility = View.GONE
                }
            } else {
                tvNowPlayingTitle.text = "Medya oynatılmıyor"
                tvNowPlayingTitle.setTextColor(Color.parseColor("#94A3B8"))
                tvNowPlayingApp.visibility = View.GONE
            }

            updateShutdownTimerUi(shutdownSec)
        }
    }

    private fun updateWolUi() {
        btnWolToggle.backgroundTintList = null
        if (wolEnabled) {
            btnWolToggle.text = "✓ Wake-on-LAN: Açık"
            btnWolToggle.setBackgroundResource(R.drawable.btn_primary_bg)
            btnWolToggle.setTextColor(Color.WHITE)
            wolButtonsRow.visibility = View.VISIBLE
        } else {
            btnWolToggle.text = "Wake-on-LAN: Kapalı"
            btnWolToggle.setBackgroundResource(R.drawable.btn_bg)
            btnWolToggle.setTextColor(Color.parseColor("#F1F5F9"))
            wolButtonsRow.visibility = View.GONE
        }

        tvWolInfo.text = if (parseMacBytes(wolMac) != null) {
            val mode = if (wolManual) "Manuel" else "Otomatik"
            "MAC: $wolMac ($mode) • Yayın: $wolBroadcast"
        } else {
            "MAC: Henüz kayıtlı değil (PC'ye bağlanın veya manuel girin)"
        }
        updateTopWolVisibility()
    }

    private fun getLocalVersionCode(): Long {
        return try {
            val pi = packageManager.getPackageInfo(packageName, 0)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                pi.longVersionCode
            } else {
                @Suppress("DEPRECATION")
                pi.versionCode.toLong()
            }
        } catch (_: Exception) {
            0L
        }
    }

    private fun getLocalVersionName(): String {
        return try {
            packageManager.getPackageInfo(packageName, 0).versionName ?: "1.0"
        } catch (_: Exception) {
            "1.0"
        }
    }

    private fun setupOtaUpdates() {
        tvAppVersion.text = "Mevcut sürüm: v${getLocalVersionName()}"
        btnUpdateNow.setOnClickListener {
            hapticTap(it)
            requestApkDownload()
        }
        btnUpdateDismiss.setOnClickListener {
            hapticTap(it)
            barUpdateAvailable.visibility = View.GONE
        }
        btnCheckUpdate.setOnClickListener {
            hapticTap(it)
            if (!isConnected) {
                Toast.makeText(this, "Önce PC'ye bağlanın", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            manualUpdateCheckPending = true
            sendJson(JSONObject().put("type", "check_apk_update"))
        }
    }

    private fun requestApkDownload() {
        if (!isConnected) {
            Toast.makeText(this, "Önce PC'ye bağlanın", Toast.LENGTH_SHORT).show()
            return
        }
        if (isDownloadingUpdate) {
            Toast.makeText(this, "Güncelleme indiriliyor...", Toast.LENGTH_SHORT).show()
            return
        }
        sendJson(JSONObject().put("type", "request_apk_download"))
    }

    private fun handleApkUpdateAvailable(msg: JSONObject) {
        val vCode = msg.optInt("versionCode", 0)
        val vName = msg.optString("versionName", "").ifEmpty { vCode.toString() }
        val size = msg.optLong("size", 0L)
        val sha256 = msg.optString("sha256", "").lowercase()
        val force = msg.optBoolean("force", false)
        val isManual = manualUpdateCheckPending
        manualUpdateCheckPending = false

        val localCode = getLocalVersionCode()
        val hasNewer = (vCode > 0 && vCode.toLong() > localCode) || force

        runOnUiThread {
            if (!hasNewer) {
                if (isManual) {
                    Toast.makeText(this, "Uygulama güncel (v${getLocalVersionName()})", Toast.LENGTH_SHORT).show()
                }
                return@runOnUiThread
            }

            pendingUpdateVersionCode = vCode
            pendingUpdateVersionName = vName
            pendingUpdateSize = size
            pendingUpdateSha256 = sha256

            val sizeKb = (size / 1024L).coerceAtLeast(1L)
            tvUpdateBanner.text = "⬆ Yeni sürüm: v$vName ($sizeKb KB)"
            barUpdateAvailable.visibility = View.VISIBLE

            val updateKey = "$vCode:$sha256"
            if (force || isManual || lastPromptedUpdateKey != updateKey) {
                lastPromptedUpdateKey = updateKey
                AlertDialog.Builder(this)
                    .setTitle("Yeni Güncelleme Hazır")
                    .setMessage("PC'de yeni PC Remote sürümü bulundu: v$vName ($sizeKb KB)\nYerel ağdan hemen indirip kurmak ister misiniz?")
                    .setPositiveButton("İndir ve Kur") { _, _ -> requestApkDownload() }
                    .setNegativeButton("Sonra", null)
                    .show()
            }
        }
    }

    private fun downloadAndInstallApk(path: String, expectedSha256: String, vName: String) {
        val host = currentHost ?: return
        val port = currentPort
        if (isDownloadingUpdate) return
        isDownloadingUpdate = true

        runOnUiThread {
            btnUpdateNow.isEnabled = false
            tvUpdateBanner.text = "⬇ İndiriliyor: v$vName..."
            barUpdateAvailable.visibility = View.VISIBLE
            Toast.makeText(this, "Güncelleme indiriliyor (v$vName)...", Toast.LENGTH_SHORT).show()
        }

        thread(name = "ApkUpdater", isDaemon = true) {
            var successFile: File? = null
            var errorMsg = ""
            try {
                val resolved = InetAddress.getByName(host)
                if (!isLocalInetAddress(resolved)) {
                    throw SecurityException("Yalnızca yerel ağdan indirme yapılabilir")
                }

                val url = "http://$host:$port$path"
                val req = Request.Builder().url(url).build()
                client.newCall(req).execute().use { resp ->
                    if (!resp.isSuccessful) {
                        throw IllegalStateException("HTTP ${resp.code}")
                    }
                    val body = resp.body ?: throw IllegalStateException("Boş yanıt")
                    val dir = File(cacheDir, "updates").apply { mkdirs() }
                    val outFile = File(dir, "PcRemote-update.apk")
                    val digest = MessageDigest.getInstance("SHA-256")

                    body.byteStream().use { input ->
                        outFile.outputStream().use { output ->
                            val buf = ByteArray(16384)
                            while (true) {
                                val n = input.read(buf)
                                if (n <= 0) break
                                output.write(buf, 0, n)
                                digest.update(buf, 0, n)
                            }
                        }
                    }

                    val actualSha = digest.digest().joinToString("") { String.format("%02x", it.toInt() and 0xFF) }
                    if (expectedSha256.isNotEmpty() && !actualSha.equals(expectedSha256, ignoreCase = true)) {
                        outFile.delete()
                        throw SecurityException("SHA-256 doğrulama başarısız")
                    }
                    successFile = outFile
                }
            } catch (ex: Exception) {
                errorMsg = ex.message ?: "İndirme hatası"
            } finally {
                isDownloadingUpdate = false
            }

            runOnUiThread {
                btnUpdateNow.isEnabled = true
                val apkFile = successFile
                if (apkFile != null) {
                    tvUpdateBanner.text = "✓ İndirildi: v$vName"
                    installDownloadedApk(apkFile)
                } else {
                    tvUpdateBanner.text = "⬆ Yeni sürüm: v$vName"
                    Toast.makeText(this, "Güncelleme başarısız: $errorMsg", Toast.LENGTH_LONG).show()
                }
            }
        }
    }

    private fun installDownloadedApk(apkFile: File) {
        if (!apkFile.exists()) return
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && !packageManager.canRequestPackageInstalls()) {
            pendingInstallFile = apkFile
            AlertDialog.Builder(this)
                .setTitle("Kurulum İzni Gerekli")
                .setMessage("Güncellemeyi kurmak için bu uygulamaya \"Bilinmeyen uygulamaları yükle\" izni verin. İzin verip döndüğünüzde kurulum otomatik açılır.")
                .setPositiveButton("Ayarları Aç") { _, _ ->
                    try {
                        val intent = Intent(
                            Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                            Uri.parse("package:$packageName")
                        )
                        startActivity(intent)
                    } catch (_: Exception) {}
                }
                .setNegativeButton("İptal", null)
                .show()
            return
        }

        try {
            val contentUri = FileProvider.getUriForFile(this, "$packageName.fileprovider", apkFile)
            val installIntent = Intent(Intent.ACTION_VIEW).apply {
                setDataAndType(contentUri, "application/vnd.android.package-archive")
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_GRANT_READ_URI_PERMISSION)
            }
            startActivity(installIntent)
        } catch (ex: Exception) {
            Toast.makeText(this, "Kurulum açılamadı: ${ex.message}", Toast.LENGTH_LONG).show()
        }
    }

    private fun setupAgyBridge() {
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val ch = NotificationChannel(
                "agy_events",
                "Antigravity Bildirimleri",
                NotificationManager.IMPORTANCE_HIGH
            ).apply {
                description = "Antigravity görev bitişi, soru ve onay bildirimleri"
                enableVibration(true)
            }
            nm.createNotificationChannel(ch)
        }
        if (Build.VERSION.SDK_INT >= 33 &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            ActivityCompat.requestPermissions(this, arrayOf(Manifest.permission.POST_NOTIFICATIONS), 101)
        }

        btnAgyBannerAction.setOnClickListener {
            hapticTap(it)
            activeAgyPrompt?.let { p -> showAgyPromptDialog(p) }
        }
        btnAgyBannerDismiss.setOnClickListener {
            hapticTap(it)
            barAgyAlert.visibility = View.GONE
        }
        btnAgyApprovalToggle.setOnClickListener {
            hapticTap(it)
            if (!isConnected) {
                Toast.makeText(this, "Önce PC'ye bağlanın", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            sendJson(JSONObject().put("type", "set_agy_approval").put("enabled", !agyApprovalEnabled))
        }
        updateAgyApprovalUi(agyApprovalEnabled)
    }

    private fun updateAgyApprovalUi(enabled: Boolean) {
        agyApprovalEnabled = enabled
        btnAgyApprovalToggle.backgroundTintList = null
        if (enabled) {
            btnAgyApprovalToggle.text = "✓ Telefondan Onay: Açık"
            btnAgyApprovalToggle.setBackgroundResource(R.drawable.btn_primary_bg)
            btnAgyApprovalToggle.setTextColor(Color.WHITE)
        } else {
            btnAgyApprovalToggle.text = "Telefondan Onay: Kapalı (Sadece Bildirim)"
            btnAgyApprovalToggle.setBackgroundResource(R.drawable.btn_bg)
            btnAgyApprovalToggle.setTextColor(Color.parseColor("#F1F5F9"))
        }
    }

    private fun vibratePattern(strong: Boolean) {
        try {
            val vib = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                (getSystemService(Context.VIBRATOR_MANAGER_SERVICE) as VibratorManager).defaultVibrator
            } else {
                @Suppress("DEPRECATION")
                getSystemService(Context.VIBRATOR_SERVICE) as Vibrator
            }
            val timings = if (strong) longArrayOf(0, 120, 80, 160) else longArrayOf(0, 140)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                vib.vibrate(VibrationEffect.createWaveform(timings, -1))
            } else {
                @Suppress("DEPRECATION")
                vib.vibrate(timings, -1)
            }
        } catch (_: Exception) {}
    }

    private fun postAgyNotification(title: String, body: String, notifId: Int) {
        if (Build.VERSION.SDK_INT >= 33 &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            return
        }
        try {
            val openIntent = Intent(this, MainActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
            }
            val pi = PendingIntent.getActivity(
                this,
                notifId,
                openIntent,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
            val notif = NotificationCompat.Builder(this, "agy_events")
                .setSmallIcon(R.mipmap.ic_launcher)
                .setContentTitle(title)
                .setContentText(body)
                .setStyle(NotificationCompat.BigTextStyle().bigText(body))
                .setPriority(NotificationCompat.PRIORITY_HIGH)
                .setAutoCancel(true)
                .setContentIntent(pi)
                .build()
            val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
            nm.notify(notifId, notif)
        } catch (_: Exception) {}
    }

    private fun sendAgyResponse(id: String, decision: String, answer: String = "") {
        sendJson(
            JSONObject()
                .put("type", "agy_respond")
                .put("id", id)
                .put("decision", decision)
                .put("answer", answer)
        )
        if (activeAgyPrompt?.id == id) {
            activeAgyPrompt = null
            barAgyAlert.visibility = View.GONE
        }
        activeAgyDialog?.dismiss()
        activeAgyDialog = null
    }

    private fun handleAgyEvent(msg: JSONObject) {
        val kind = msg.optString("kind", "stop")
        val project = msg.optString("project", "Antigravity")
        val reason = msg.optString("reason", "")
        val error = msg.optString("error", "")
        val summary = msg.optString("summary", "")
        val prompt = msg.optString("prompt", "")

        val (title, shortBanner, strongVib) = when (kind) {
            "stop" -> {
                if (error.isNotEmpty() || reason == "ERROR") {
                    Triple("Antigravity Hata ($project)", "⚠ Hata ($project): ${error.ifEmpty { summary }}", true)
                } else {
                    Triple("Antigravity Bitti ($project)", "✓ Bitti ($project): ${summary.ifEmpty { prompt.ifEmpty { "Görev tamamlandı" } }}", false)
                }
            }
            "question" -> Triple("Antigravity Soru ($project)", "❓ Soru ($project): $summary", true)
            "approval" -> Triple("Antigravity Onay Bekliyor ($project)", "🔐 Onay ($project): $summary", true)
            else -> Triple("Antigravity ($project)", summary.ifEmpty { "Bildirim" }, false)
        }
        val body = listOf(summary, error, prompt).firstOrNull { it.isNotBlank() } ?: "Tamamlandı."

        runOnUiThread {
            tvAgyStatus.text = shortBanner
            tvAgyBanner.text = shortBanner
            btnAgyBannerAction.visibility = View.GONE
            barAgyAlert.visibility = View.VISIBLE
            vibratePattern(strongVib)
            postAgyNotification(title, body, 2001)
        }
    }

    private fun handleAgyPrompt(msg: JSONObject) {
        val optsArr = msg.optJSONArray("options")
        val options = mutableListOf<String>()
        if (optsArr != null) {
            for (i in 0 until optsArr.length()) {
                val s = optsArr.optString(i, "")
                if (s.isNotEmpty()) options.add(s)
            }
        }
        val p = AgyPrompt(
            id = msg.optString("id", ""),
            kind = msg.optString("kind", "approval"),
            project = msg.optString("project", "Antigravity"),
            title = msg.optString("title", "Onay Gerekli"),
            body = msg.optString("body", ""),
            summary = msg.optString("summary", ""),
            options = options
        )
        if (p.id.isEmpty()) return

        runOnUiThread {
            activeAgyPrompt = p
            val icon = if (p.kind == "question") "❓" else "🔐"
            val bannerTxt = "$icon ${p.title} (${p.project}): ${p.summary.ifEmpty { p.body }}"
            tvAgyStatus.text = bannerTxt
            tvAgyBanner.text = bannerTxt
            btnAgyBannerAction.visibility = View.VISIBLE
            barAgyAlert.visibility = View.VISIBLE
            vibratePattern(true)
            postAgyNotification("${p.title} (${p.project})", p.body.ifEmpty { p.summary }, 2002)
            showAgyPromptDialog(p)
        }
    }

    private fun showAgyPromptDialog(p: AgyPrompt) {
        activeAgyDialog?.dismiss()
        val density = resources.displayMetrics.density
        val pad = (16 * density).toInt()
        val layout = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, (10 * density).toInt(), pad, (6 * density).toInt())
        }

        if (p.summary.isNotEmpty() && p.summary != p.body) {
            layout.addView(TextView(this).apply {
                text = p.summary
                textSize = 13f
                setTypeface(null, Typeface.BOLD)
                setTextColor(Color.parseColor("#F1F5F9"))
                setPadding(0, 0, 0, (8 * density).toInt())
            })
        }

        if (p.body.isNotEmpty()) {
            layout.addView(TextView(this).apply {
                text = p.body
                textSize = 12f
                typeface = Typeface.MONOSPACE
                setTextColor(Color.parseColor("#CBD5E1"))
                setBackgroundResource(R.drawable.panel_bg)
                val inner = (10 * density).toInt()
                setPadding(inner, inner, inner, inner)
            })
        }

        val builder = AlertDialog.Builder(this)
            .setTitle("${if (p.kind == "question") "❓" else "🔐"} ${p.title} • ${p.project}")
            .setView(layout)

        if (p.kind == "question" && p.options.isNotEmpty()) {
            p.options.forEach { opt ->
                val btn = Button(this).apply {
                    text = opt
                    isAllCaps = false
                    textSize = 13f
                    setTextColor(Color.WHITE)
                    setBackgroundResource(R.drawable.btn_bg)
                    val lp = LinearLayout.LayoutParams(
                        LinearLayout.LayoutParams.MATCH_PARENT,
                        LinearLayout.LayoutParams.WRAP_CONTENT
                    )
                    lp.topMargin = (8 * density).toInt()
                    layoutParams = lp
                    setOnClickListener { sendAgyResponse(p.id, "answer", opt) }
                }
                layout.addView(btn)
            }
            builder.setNeutralButton("PC'de Yanıtla") { _, _ -> sendAgyResponse(p.id, "ask") }
            builder.setNegativeButton("Sonra", null)
        } else {
            builder.setPositiveButton("✓ Onayla") { _, _ -> sendAgyResponse(p.id, "allow") }
            builder.setNegativeButton("✕ Reddet") { _, _ -> sendAgyResponse(p.id, "deny") }
            builder.setNeutralButton("PC'de Sor") { _, _ -> sendAgyResponse(p.id, "ask") }
        }

        activeAgyDialog = builder.show()
    }

    private fun setupWol(prefs: android.content.SharedPreferences) {
        updateWolUi()
        btnWolToggle.setOnClickListener {
            wolEnabled = !wolEnabled
            prefs.edit().putBoolean("wol_enabled", wolEnabled).apply()
            updateWolUi()
        }
        btnWolWake.setOnClickListener { sendWakeOnLan(prefs) }
        btnTopWol.setOnClickListener { sendWakeOnLan(prefs) }
        btnWolEdit.setOnClickListener { showWolEditDialog(prefs) }
    }

    private fun sendWakeOnLan(prefs: android.content.SharedPreferences) {
        val macBytes = parseMacBytes(wolMac)
        if (macBytes == null) {
            showWolEditDialog(prefs)
            return
        }
        val packet = ByteArray(102)
        for (i in 0 until 6) packet[i] = 0xFF.toByte()
        for (i in 0 until 16) {
            System.arraycopy(macBytes, 0, packet, 6 + i * 6, 6)
        }

        val targetMac = wolMac
        val configuredBroadcast = wolBroadcast
        val hostSnapshot = currentHost

        thread(name = "WolSender", isDaemon = true) {
            val targets = LinkedHashSet<String>()
            if (configuredBroadcast.isNotBlank()) targets.add(configuredBroadcast.trim())
            if (!hostSnapshot.isNullOrBlank()) {
                val parts = hostSnapshot.trim().split(".")
                if (parts.size == 4 && parts.all { it.toIntOrNull() in 0..255 }) {
                    targets.add("${parts[0]}.${parts[1]}.${parts[2]}.255")
                }
            }
            targets.add("255.255.255.255")

            var sentAny = false
            try {
                DatagramSocket().use { sock ->
                    sock.broadcast = true
                    repeat(2) { attempt ->
                        for (t in targets) {
                            try {
                                val addr = InetAddress.getByName(t)
                                if (!isAllowedWolTarget(addr)) continue
                                sock.send(DatagramPacket(packet, packet.size, addr, 9))
                                sock.send(DatagramPacket(packet, packet.size, addr, 7))
                                sentAny = true
                            } catch (_: Exception) {}
                        }
                        if (attempt == 0) Thread.sleep(30L)
                    }
                }
            } catch (_: Exception) {}

            runOnUiThread {
                val msg = if (sentAny) {
                    "⚡ Uyandirma paketi gonderildi ($targetMac)"
                } else {
                    "Uyandirma paketi gonderilemedi"
                }
                Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
            }
        }
    }

    private fun showWolEditDialog(prefs: android.content.SharedPreferences) {
        val density = resources.displayMetrics.density
        val pad = (16 * density).toInt()
        val layout = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, pad, pad, (6 * density).toInt())
        }

        val etMac = EditText(this).apply {
            hint = "MAC (orn. AA:BB:CC:DD:EE:FF)"
            setText(wolMac)
            isSingleLine = true
        }
        val etBcast = EditText(this).apply {
            hint = "Broadcast IP (orn. 192.168.1.255)"
            setText(wolBroadcast)
            isSingleLine = true
        }

        if (wolAdapters.isNotEmpty()) {
            val tvList = TextView(this).apply {
                text = "PC Ag Bagdastiricilari:"
                textSize = 12f
                setTextColor(Color.parseColor("#94A3B8"))
                setPadding(0, 0, 0, (6 * density).toInt())
            }
            layout.addView(tvList)
            wolAdapters.forEach { ad ->
                val pick = Button(this).apply {
                    text = "${ad.name}\n${ad.mac} • ${ad.broadcastIp}"
                    isAllCaps = false
                    textSize = 12f
                    setOnClickListener {
                        etMac.setText(ad.mac)
                        etBcast.setText(ad.broadcastIp)
                    }
                }
                layout.addView(pick)
            }
        }

        layout.addView(etMac)
        layout.addView(etBcast)

        val builder = AlertDialog.Builder(this)
            .setTitle("Wake-on-LAN Ayarlari")
            .setView(layout)
            .setPositiveButton("Kaydet", null)
            .setNegativeButton("Iptal", null)

        if (wolManual) {
            builder.setNeutralButton("Otomatik Al") { _, _ ->
                wolManual = false
                prefs.edit().putBoolean("wol_manual", false).apply()
                if (isConnected) sendJson(JSONObject().put("type", "get_pc_settings"))
                updateWolUi()
            }
        }

        val dialog = builder.create()
        dialog.show()
        dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener {
            val rawMac = etMac.text.toString().trim().uppercase()
            val macBytes = parseMacBytes(rawMac)
            if (macBytes == null) {
                etMac.error = "Gecerli MAC girin (AA:BB:CC:DD:EE:FF)"
                return@setOnClickListener
            }
            val formattedMac = macBytes.joinToString(":") { String.format("%02X", it.toInt() and 0xFF) }
            val rawBcast = etBcast.text.toString().trim().ifEmpty { "255.255.255.255" }
            wolMac = formattedMac
            wolBroadcast = rawBcast
            wolManual = true
            prefs.edit()
                .putString("wol_mac", wolMac)
                .putString("wol_broadcast", wolBroadcast)
                .putBoolean("wol_manual", true)
                .apply()
            updateWolUi()
            dialog.dismiss()
        }
    }

    private fun setupKeyboard() {
        val clearKeyboardFn = bindLiveTypingInput(etKeyboard, 60)

        findViewById<Button>(R.id.keyEsc).setOnClickListener { sendKey("esc") }
        findViewById<Button>(R.id.keyTab).setOnClickListener { sendKey("tab") }
        findViewById<Button>(R.id.keyBksp).setOnClickListener { sendKey("backspace") }
        findViewById<Button>(R.id.keyEnter).setOnClickListener {
            sendKey("enter")
            clearKeyboardFn()
        }
        findViewById<Button>(R.id.keyWin).setOnClickListener { sendKey("win") }
        findViewById<Button>(R.id.keyAltTab).setOnClickListener { sendKey("tab", listOf("alt")) }
        findViewById<Button>(R.id.keyDel).setOnClickListener { sendKey("delete") }
        findViewById<Button>(R.id.keyF11).setOnClickListener { sendKey("f11") }
        findViewById<Button>(R.id.keyCtrlC).setOnClickListener { sendKey("c", listOf("ctrl")) }
        findViewById<Button>(R.id.keyCtrlV).setOnClickListener { sendKey("v", listOf("ctrl")) }
        findViewById<Button>(R.id.keyCtrlZ).setOnClickListener { sendKey("z", listOf("ctrl")) }
        findViewById<Button>(R.id.keyCtrlA).setOnClickListener { sendKey("a", listOf("ctrl")) }
        findViewById<Button>(R.id.keyUp).setOnClickListener { sendKey("up") }
        findViewById<Button>(R.id.keyDown).setOnClickListener { sendKey("down") }
        findViewById<Button>(R.id.keyLeft).setOnClickListener { sendKey("left") }
        findViewById<Button>(R.id.keyRight).setOnClickListener { sendKey("right") }
    }

    @SuppressLint("ClickableViewAccessibility")
    private fun setupMedia() {
        fun bindMedia(id: Int, action: String) {
            findViewById<Button>(id).setOnClickListener {
                sendJson(JSONObject().put("type", "media").put("action", action))
            }
        }
        fun bindMediaHold(id: Int, action: String) {
            var repeating = false
            val runnable = object : Runnable {
                override fun run() {
                    if (repeating) {
                        sendJson(JSONObject().put("type", "media").put("action", action))
                        mainHandler.postDelayed(this, 90)
                    }
                }
            }
            findViewById<Button>(id).setOnTouchListener { v, ev ->
                when (ev.actionMasked) {
                    MotionEvent.ACTION_DOWN -> {
                        v.isPressed = true
                        repeating = true
                        sendJson(JSONObject().put("type", "media").put("action", action))
                        mainHandler.postDelayed(runnable, 320)
                        true
                    }
                    MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                        v.isPressed = false
                        repeating = false
                        mainHandler.removeCallbacks(runnable)
                        true
                    }
                    else -> false
                }
            }
        }

        bindMedia(R.id.miniPrev, "media_prev")
        bindMedia(R.id.miniPlay, "media_play_pause")
        bindMedia(R.id.miniNext, "media_next")
        bindMedia(R.id.miniMute, "vol_mute")
        bindMediaHold(R.id.miniVolDown, "vol_down")
        bindMediaHold(R.id.miniVolUp, "vol_up")

        bindMedia(R.id.mediaPrev, "media_prev")
        bindMedia(R.id.mediaPlay, "media_play_pause")
        bindMedia(R.id.mediaNext, "media_next")
        bindMedia(R.id.mediaMute, "vol_mute")
        bindMediaHold(R.id.mediaVolDown, "vol_down")
        bindMediaHold(R.id.mediaVolUp, "vol_up")

        findViewById<Button>(R.id.mediaSpace).setOnClickListener { sendKey("space") }
        findViewById<Button>(R.id.mediaFullscreen).setOnClickListener { sendKey("f") }
    }

    override fun onKeyDown(keyCode: Int, event: KeyEvent?): Boolean {
        if (isConnected) {
            if (keyCode == KeyEvent.KEYCODE_VOLUME_UP) {
                sendJson(JSONObject().put("type", "media").put("action", "vol_up"))
                return true
            }
            if (keyCode == KeyEvent.KEYCODE_VOLUME_DOWN) {
                sendJson(JSONObject().put("type", "media").put("action", "vol_down"))
                return true
            }
        }
        return super.onKeyDown(keyCode, event)
    }

    private fun enqueueMove(dx: Int, dy: Int) {
        pendingMoveX.addAndGet(dx)
        pendingMoveY.addAndGet(dy)
        synchronized(senderLock) { senderLock.notify() }
    }

    private fun enqueueScroll(dx: Int, dy: Int) {
        pendingScrollX.addAndGet(dx)
        pendingScrollY.addAndGet(dy)
        synchronized(senderLock) { senderLock.notify() }
    }

    private fun startInputSender() {
        senderRunning = true
        thread(name = "InputSender", isDaemon = true) {
            val udpBuf = ByteArray(10)
            udpBuf[0] = 0xFE.toByte()
            val udpPkt = DatagramPacket(udpBuf, 10)
            try {
                udpSocket = DatagramSocket()
            } catch (_: Exception) {}

            fun sendBinaryMotion(op: Byte, rawDx: Int, rawDy: Int) {
                val dx = rawDx.coerceIn(-32767, 32767)
                val dy = rawDy.coerceIn(-32767, 32767)
                val addr = udpAddress
                val sock = udpSocket
                if (udpReady && addr != null && sock != null) {
                    val tok = udpToken
                    udpBuf[1] = (tok shr 24).toByte()
                    udpBuf[2] = (tok shr 16).toByte()
                    udpBuf[3] = (tok shr 8).toByte()
                    udpBuf[4] = tok.toByte()
                    udpBuf[5] = op
                    udpBuf[6] = (dx shr 8).toByte()
                    udpBuf[7] = dx.toByte()
                    udpBuf[8] = (dy shr 8).toByte()
                    udpBuf[9] = dy.toByte()
                    try {
                        udpPkt.address = addr
                        udpPkt.port = udpPort
                        sock.send(udpPkt)
                    } catch (_: Exception) {}
                } else {
                    webSocket?.send(
                        ByteString.of(
                            op,
                            (dx shr 8).toByte(),
                            dx.toByte(),
                            (dy shr 8).toByte(),
                            dy.toByte()
                        )
                    )
                }
            }

            while (senderRunning) {
                synchronized(senderLock) {
                    while (senderRunning &&
                        pendingMoveX.get() == 0 &&
                        pendingMoveY.get() == 0 &&
                        pendingScrollX.get() == 0 &&
                        pendingScrollY.get() == 0
                    ) {
                        try {
                            senderLock.wait()
                        } catch (_: InterruptedException) {
                            break
                        }
                    }
                }
                if (!senderRunning) break

                val mx = pendingMoveX.getAndSet(0)
                val my = pendingMoveY.getAndSet(0)
                val sx = pendingScrollX.getAndSet(0)
                val sy = pendingScrollY.getAndSet(0)
                var sent = false

                if (mx != 0 || my != 0) {
                    sendBinaryMotion(1.toByte(), mx, my)
                    sent = true
                }
                if (sx != 0 || sy != 0) {
                    sendBinaryMotion(2.toByte(), sx, sy)
                    sent = true
                }
                if (sent && !udpReady) {
                    try {
                        Thread.sleep(4L)
                    } catch (_: InterruptedException) {
                        break
                    }
                }
            }
        }
    }

    private fun probeUdp(host: String, port: Int, token: Long) {
        thread(name = "UdpProbe", isDaemon = true) {
            try {
                val addr = InetAddress.getByName(host)
                val ping = byteArrayOf(
                    0xFE.toByte(),
                    (token shr 24).toByte(),
                    (token shr 16).toByte(),
                    (token shr 8).toByte(),
                    token.toByte(),
                    0x00, 0x00, 0x00, 0x00, 0x00
                )
                DatagramSocket().use { sock ->
                    sock.soTimeout = 400
                    val pkt = DatagramPacket(ping, ping.size, addr, port)
                    val recvBuf = ByteArray(16)
                    val recvPkt = DatagramPacket(recvBuf, recvBuf.size)
                    for (attempt in 0 until 2) {
                        sock.send(pkt)
                        try {
                            sock.receive(recvPkt)
                            if (recvPkt.length >= 6 &&
                                recvBuf[0] == 0xFE.toByte() &&
                                recvBuf[1] == ping[1] &&
                                recvBuf[2] == ping[2] &&
                                recvBuf[3] == ping[3] &&
                                recvBuf[4] == ping[4] &&
                                recvBuf[5] == 0x00.toByte()
                            ) {
                                if (udpToken == token && isConnected) {
                                    udpAddress = addr
                                    udpPort = port
                                    udpReady = true
                                    setStatus(true, "Bagli (Hizli UDP): $host")
                                }
                                return@thread
                            }
                        } catch (_: Exception) {
                            if (attempt == 0) Thread.sleep(80L)
                        }
                    }
                }
            } catch (_: Exception) {}
        }
    }

    private fun sendKey(key: String, mods: List<String>? = null) {
        val obj = JSONObject().put("type", "key").put("key", key)
        if (!mods.isNullOrEmpty()) {
            obj.put("mods", JSONArray(mods))
        }
        sendJson(obj)
    }

    private fun sendJson(obj: JSONObject) {
        webSocket?.send(obj.toString())
    }

    private fun setStatus(connected: Boolean, text: String) {
        runOnUiThread {
            isConnected = connected
            statusDot.backgroundTintList = android.content.res.ColorStateList.valueOf(
                Color.parseColor(if (connected) "#22C55E" else "#EF4444")
            )
            tvStatus.text = text
            updateTopWolVisibility()
        }
    }

    private fun isLocalInetAddress(addr: InetAddress): Boolean {
        if (addr.isLoopbackAddress || addr.isSiteLocalAddress || addr.isLinkLocalAddress) return true
        val bytes = addr.address
        return bytes.size == 16 && (bytes[0].toInt() and 0xFE) == 0xFC
    }

    private fun computeHmacHex(pin: String, nonce: String): String {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(pin.toByteArray(Charsets.UTF_8), "HmacSHA256"))
        val digest = mac.doFinal(nonce.toByteArray(Charsets.UTF_8))
        val sb = StringBuilder(digest.size * 2)
        for (b in digest) {
            sb.append(String.format("%02x", b.toInt() and 0xFF))
        }
        return sb.toString()
    }

    private fun sendAuth(pin: String) {
        val device = Build.MODEL ?: "Android"
        sendJson(
            JSONObject()
                .put("type", "auth")
                .put("hmac", computeHmacHex(pin, currentAuthNonce))
                .put("device", device)
        )
    }

    private fun attemptAutoReconnect() {
        if (!isForeground || isConnected || isConnecting || awaitingPinInput) return
        if (System.currentTimeMillis() < authLockedUntilMs) return
        val host = currentHost
        if (!host.isNullOrEmpty()) {
            connect(host, currentPort)
        } else {
            discoverAndAutoConnect()
        }
    }

    private fun scheduleForegroundReconnect(failedHost: String) {
        if (!isForeground || isConnected || isConnecting || awaitingPinInput) return
        if (System.currentTimeMillis() < authLockedUntilMs) return
        consecutiveConnectFailures++
        if (consecutiveConnectFailures > 3) return

        val delayMs = consecutiveConnectFailures * 2000L
        mainHandler.removeCallbacks(autoReconnectRunnable)
        if (consecutiveConnectFailures >= 2) {
            mainHandler.postDelayed({
                if (!isForeground || isConnected || isConnecting || awaitingPinInput) return@postDelayed
                if (System.currentTimeMillis() < authLockedUntilMs) return@postDelayed
                discoverDevices { devices ->
                    if (!isForeground || isConnected || isConnecting || awaitingPinInput) return@discoverDevices
                    if (devices.size == 1) {
                        connect(devices[0].second, devices[0].third)
                    } else if (failedHost.isNotEmpty()) {
                        connect(failedHost, currentPort)
                    }
                }
            }, delayMs)
        } else {
            mainHandler.postDelayed(autoReconnectRunnable, delayMs)
        }
    }

    private fun connect(host: String, port: Int) {
        mainHandler.removeCallbacks(autoReconnectRunnable)
        val gen = ++activeConnectionGen
        isConnecting = true
        awaitingPinInput = false
        udpReady = false
        serverSupportsV12 = false
        currentAuthNonce = ""
        val prevWs = webSocket
        webSocket = null
        prevWs?.close(1000, "reconnect")
        currentHost = host
        currentPort = port
        setStatus(false, "Bağlanıyor: $host...")

        thread(name = "LanCheckConnect", isDaemon = true) {
            val isLocal = try {
                val resolved = InetAddress.getByName(host)
                isLocalInetAddress(resolved)
            } catch (_: Exception) {
                false
            }
            if (gen != activeConnectionGen) return@thread
            if (!isLocal) {
                isConnecting = false
                runOnUiThread {
                    if (gen != activeConnectionGen) return@runOnUiThread
                    setStatus(false, "Engellendi: Sadece yerel ağ (LAN)")
                    AlertDialog.Builder(this)
                        .setTitle("Yerel Ağ Zorunlu")
                        .setMessage("PC Remote yalnızca yerel ağ (LAN) adreslerine bağlanır.\n($host engellendi)")
                        .setPositiveButton("Tamam", null)
                        .show()
                }
                return@thread
            }

            val req = Request.Builder().url("ws://$host:$port/ws").build()
            val newWs = client.newWebSocket(req, object : WebSocketListener() {
                override fun onOpen(webSocket: WebSocket, response: Response) {
                    if (gen != activeConnectionGen) return
                    getSharedPreferences("pc_remote", Context.MODE_PRIVATE).edit()
                        .putString("host", host).putInt("port", port).apply()
                    setStatus(false, "Doğrulanıyor: $host...")
                }

                override fun onMessage(webSocket: WebSocket, text: String) {
                    if (gen != activeConnectionGen) return
                    try {
                        val msg = JSONObject(text)
                        when (msg.optString("type")) {
                            "auth_required" -> {
                                currentAuthNonce = msg.optString("nonce", "")
                                if (msg.optBoolean("required")) {
                                    val pin = savedPin
                                    if (!pin.isNullOrEmpty()) {
                                        sendAuth(pin)
                                    } else {
                                        isConnecting = false
                                        awaitingPinInput = true
                                        runOnUiThread { showPinDialog(false, null) }
                                    }
                                } else {
                                    isConnecting = false
                                    consecutiveConnectFailures = 0
                                    mainHandler.removeCallbacks(autoReconnectRunnable)
                                    setStatus(true, "Bağlı: $host")
                                    sendJson(
                                        JSONObject()
                                            .put("type", "hello")
                                            .put("device", Build.MODEL ?: "Android")
                                    )
                                    serverSupportsV12 = msg.optString("version", "").isNotEmpty()
                                    val tok = msg.optLong("udpToken", 0L)
                                    val uPort = msg.optInt("udpPort", 8766)
                                    if (tok != 0L) {
                                        udpToken = tok
                                        udpPort = uPort
                                        udpReady = false
                                        probeUdp(host, uPort, tok)
                                    }
                                }
                            }
                            "auth_ok" -> {
                                isConnecting = false
                                consecutiveConnectFailures = 0
                                mainHandler.removeCallbacks(autoReconnectRunnable)
                                setStatus(true, "Bağlı: $host")
                                serverSupportsV12 = msg.optString("version", "").isNotEmpty()
                                if (currentTab == 3) {
                                    runOnUiThread { startSystemStatusPolling() }
                                }
                                val tok = msg.optLong("udpToken", 0L)
                                val uPort = msg.optInt("udpPort", 8766)
                                if (tok != 0L) {
                                    udpToken = tok
                                    udpPort = uPort
                                    udpReady = false
                                    probeUdp(host, uPort, tok)
                                }
                            }
                            "auth_fail" -> {
                                isConnecting = false
                                awaitingPinInput = true
                                val nextNonce = msg.optString("nonce", "")
                                if (nextNonce.isNotEmpty()) currentAuthNonce = nextNonce
                                val remaining = msg.optInt("remaining", -1)
                                savedPin = null
                                getSharedPreferences("pc_remote", Context.MODE_PRIVATE).edit()
                                    .remove("pin").apply()
                                val hintMsg = if (remaining > 0) {
                                    "Hatalı PIN! Kalan deneme: $remaining"
                                } else {
                                    "Hatalı PIN! Tekrar girin"
                                }
                                runOnUiThread { showPinDialog(true, hintMsg) }
                            }
                            "auth_locked" -> {
                                isConnecting = false
                                val secs = msg.optInt("seconds", 60)
                                authLockedUntilMs = System.currentTimeMillis() + secs * 1000L
                                setStatus(false, "Kilitli: $secs sn bekleyin")
                                runOnUiThread {
                                    AlertDialog.Builder(this@MainActivity)
                                        .setTitle("Güvenlik Kilidi")
                                        .setMessage("Çok fazla hatalı PIN denemesi. $secs saniye sonra tekrar deneyin.")
                                        .setPositiveButton("Tamam", null)
                                        .show()
                                }
                            }
                            "audio_state" -> {
                                handleAudioState(msg)
                            }
                            "pc_settings" -> {
                                val enabled = msg.optBoolean("autostart", false)
                                val agyApp = msg.optBoolean("agyApproval", true)
                                val mac = msg.optString("mac", "").trim()
                                val bcast = msg.optString("broadcastIp", "255.255.255.255").trim()
                                val arr = msg.optJSONArray("wolAdapters")
                                val parsed = mutableListOf<WolAdapter>()
                                if (arr != null) {
                                    for (i in 0 until arr.length()) {
                                        val obj = arr.optJSONObject(i) ?: continue
                                        val aMac = obj.optString("mac", "").trim()
                                        if (aMac.isNotEmpty()) {
                                            parsed.add(
                                                WolAdapter(
                                                    name = obj.optString("name", "Ag"),
                                                    mac = aMac,
                                                    broadcastIp = obj.optString("broadcastIp", "255.255.255.255")
                                                )
                                            )
                                        }
                                    }
                                }
                                runOnUiThread {
                                    updateAutostartUi(enabled)
                                    updateAgyApprovalUi(agyApp)
                                    if (parsed.isNotEmpty()) wolAdapters = parsed
                                    if (mac.isNotEmpty() && (wolMac.isEmpty() || !wolManual)) {
                                        wolMac = mac
                                        wolBroadcast = bcast.ifEmpty { "255.255.255.255" }
                                        getSharedPreferences("pc_remote", Context.MODE_PRIVATE).edit()
                                            .putString("wol_mac", wolMac)
                                            .putString("wol_broadcast", wolBroadcast)
                                            .apply()
                                    }
                                    updateWolUi()
                                }
                            }
                            "ghelper_state" -> {
                                val installed = msg.optBoolean("installed", false)
                                val modeId = msg.optInt("modeId", -1)
                                val modeName = msg.optString("modeName", "")
                                runOnUiThread { updateGHelperUi(installed, modeId, modeName) }
                            }
                            "brightness_state" -> {
                                val supported = msg.optBoolean("supported", false)
                                val level = msg.optInt("level", 50)
                                runOnUiThread { updateBrightnessUi(supported, level) }
                            }
                            "clipboard_state" -> {
                                val clipContent = msg.optString("text", "")
                                runOnUiThread {
                                    if (clipContent.isEmpty()) {
                                        tvClipPreview.text = "PC panosu boş."
                                        Toast.makeText(this@MainActivity, "PC panosu boş", Toast.LENGTH_SHORT).show()
                                    } else {
                                        val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
                                        cm.setPrimaryClip(ClipData.newPlainText("PC Remote", clipContent))
                                        tvClipPreview.text = "Alındı: ${clipContent.replace('\n', ' ').take(60)}"
                                        Toast.makeText(this@MainActivity, "PC panosu telefona kopyalandı", Toast.LENGTH_SHORT).show()
                                    }
                                }
                            }
                            "clipboard_ack" -> {
                                val ok = msg.optBoolean("ok", false)
                                val pasted = msg.optBoolean("pasted", false)
                                runOnUiThread {
                                    val toast = when {
                                        !ok -> "Pano aktarılamadı"
                                        pasted -> "PC'ye yapıştırıldı"
                                        else -> "PC panosuna kopyalandı"
                                    }
                                    Toast.makeText(this@MainActivity, toast, Toast.LENGTH_SHORT).show()
                                }
                            }
                            "power_state" -> {
                                val ok = msg.optBoolean("ok", false)
                                val action = msg.optString("action", "")
                                val secs = msg.optInt("shutdownRemainingSec", 0)
                                runOnUiThread {
                                    updateShutdownTimerUi(secs)
                                    val notice = when {
                                        !ok && action.isNotEmpty() -> "İşlem başarısız"
                                        action == "lock" -> "PC kilitlendi"
                                        action == "screen_off" -> "Ekran kapatıldı"
                                        action == "sleep" -> "PC uyku moduna alınıyor"
                                        action == "restart" -> "PC yeniden başlatılıyor"
                                        action == "cancel_shutdown" -> "Kapatma iptal edildi"
                                        action == "shutdown" && secs > 0 -> "Zamanlı kapatma ayarlandı"
                                        action == "shutdown" -> "PC kapatılıyor"
                                        else -> ""
                                    }
                                    if (notice.isNotEmpty()) {
                                        Toast.makeText(this@MainActivity, notice, Toast.LENGTH_SHORT).show()
                                    }
                                }
                            }
                            "launch_ack" -> {
                                val ok = msg.optBoolean("ok", false)
                                val label = msg.optString("label", "")
                                runOnUiThread {
                                    val toast = if (ok) "Açılıyor: $label" else "Başlatılamadı${if (label.isNotEmpty()) ": $label" else ""}"
                                    Toast.makeText(this@MainActivity, toast, Toast.LENGTH_SHORT).show()
                                }
                            }
                            "system_status" -> {
                                handleSystemStatus(msg)
                            }
                            "apk_update_available" -> {
                                handleApkUpdateAvailable(msg)
                            }
                            "apk_update_none" -> {
                                if (manualUpdateCheckPending) {
                                    manualUpdateCheckPending = false
                                    runOnUiThread {
                                        Toast.makeText(this@MainActivity, "PC'de güncelleme APK'sı bulunamadı", Toast.LENGTH_SHORT).show()
                                    }
                                }
                            }
                            "apk_download_ready" -> {
                                val dlPath = msg.optString("path", "")
                                val dlSha = msg.optString("sha256", "")
                                val dlName = msg.optString("versionName", pendingUpdateVersionName)
                                if (dlPath.startsWith("/apk?token=")) {
                                    downloadAndInstallApk(dlPath, dlSha, dlName)
                                }
                            }
                            "agy_event" -> {
                                handleAgyEvent(msg)
                            }
                            "agy_prompt" -> {
                                handleAgyPrompt(msg)
                            }
                            "agy_prompt_resolved" -> {
                                val resId = msg.optString("id", "")
                                runOnUiThread {
                                    if (activeAgyPrompt?.id == resId) {
                                        activeAgyPrompt = null
                                        activeAgyDialog?.dismiss()
                                        activeAgyDialog = null
                                        barAgyAlert.visibility = View.GONE
                                    }
                                }
                            }
                        }
                    } catch (_: Exception) {}
                }

                override fun onMessage(webSocket: WebSocket, bytes: ByteString) {
                    if (gen != activeConnectionGen) return
                    if (!isScreenStreaming || bytes.size <= 5 || bytes[0] != 0x10.toByte()) return
                    if (!decodingFrame.compareAndSet(false, true)) return
                    decodeExecutor.execute {
                        try {
                            val arr = bytes.toByteArray()
                            val bmp = BitmapFactory.decodeByteArray(arr, 5, arr.size - 5)
                            if (bmp != null) {
                                runOnUiThread {
                                    if (!isScreenStreaming) return@runOnUiThread
                                    if (screenIdleOverlay.visibility != View.GONE) {
                                        screenIdleOverlay.visibility = View.GONE
                                    }
                                    screenTouchView.updateFrame(bmp)
                                    fpsCounter++
                                    val now = System.currentTimeMillis()
                                    if (now - fpsLastTs >= 1000L) {
                                        tvScreenFps.text = "$fpsCounter fps"
                                        fpsCounter = 0
                                        fpsLastTs = now
                                    }
                                }
                            }
                        } catch (_: Exception) {
                        } finally {
                            decodingFrame.set(false)
                        }
                    }
                }

                override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                    if (gen != activeConnectionGen) return
                    this@MainActivity.webSocket = null
                    isConnecting = false
                    udpReady = false
                    serverSupportsV12 = false
                    runOnUiThread {
                        stopSystemStatusPolling()
                        stopScreenStream()
                    }
                    setStatus(false, "Bağlantı koptu (Dokun)")
                    mainHandler.post { scheduleForegroundReconnect(host) }
                }

                override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                    if (gen != activeConnectionGen) return
                    this@MainActivity.webSocket = null
                    isConnecting = false
                    udpReady = false
                    serverSupportsV12 = false
                    runOnUiThread {
                        stopSystemStatusPolling()
                        stopScreenStream()
                    }
                    setStatus(false, "Bağlanamadı (Dokun)")
                    mainHandler.post { scheduleForegroundReconnect(host) }
                }
            })
            if (gen == activeConnectionGen) {
                webSocket = newWs
            } else {
                newWs.close(1000, "stale")
            }
        }
    }

    private fun showPinDialog(wrong: Boolean, message: String? = null) {
        val input = EditText(this).apply {
            inputType = InputType.TYPE_CLASS_NUMBER or InputType.TYPE_NUMBER_VARIATION_PASSWORD
            hint = message ?: if (wrong) "Hatalı PIN! Tekrar girin" else "PIN kodunu girin"
        }
        AlertDialog.Builder(this)
            .setTitle("PIN Gerekli")
            .setView(input)
            .setPositiveButton("Bağlan") { _, _ ->
                awaitingPinInput = false
                isConnecting = true
                val pin = input.text.toString().trim()
                savedPin = pin
                getSharedPreferences("pc_remote", Context.MODE_PRIVATE).edit().putString("pin", pin).apply()
                sendAuth(pin)
            }
            .setNegativeButton("İptal") { _, _ ->
                awaitingPinInput = false
            }
            .show()
    }

    private fun discoverDevices(onFound: (List<Triple<String, String, Int>>) -> Unit) {
        thread {
            val found = mutableListOf<Triple<String, String, Int>>()
            try {
                DatagramSocket().use { sock ->
                    sock.broadcast = true
                    sock.soTimeout = 900
                    val data = "PC_REMOTE_DISCOVER".toByteArray()
                    val pkt = DatagramPacket(data, data.size, InetAddress.getByName("255.255.255.255"), 8766)
                    sock.send(pkt)

                    val buf = ByteArray(1024)
                    val deadline = System.currentTimeMillis() + 900
                    while (System.currentTimeMillis() < deadline) {
                        val resp = DatagramPacket(buf, buf.size)
                        sock.receive(resp)
                        if (!isLocalInetAddress(resp.address)) continue
                        val json = JSONObject(String(resp.data, 0, resp.length))
                        val ip = resp.address.hostAddress ?: continue
                        val name = json.optString("name", ip)
                        val port = json.optInt("port", 8765)
                        if (found.none { it.second == ip }) {
                            found.add(Triple(name, ip, port))
                        }
                    }
                }
            } catch (_: Exception) {}
            runOnUiThread { onFound(found) }
        }
    }

    private fun discoverAndAutoConnect() {
        setStatus(false, "PC araniyor...")
        discoverDevices { devices ->
            if (devices.size == 1) {
                connect(devices[0].second, devices[0].third)
            } else {
                setStatus(false, "Bagli degil (Dokun)")
                showConnectDialog(devices)
            }
        }
    }

    private fun showConnectDialog(initialDevices: List<Triple<String, String, Int>> = emptyList()) {
        val layout = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(40, 24, 40, 12)
        }
        val etIp = EditText(this).apply {
            hint = "PC IP Adresi (orn. 192.168.1.42)"
            setText(currentHost ?: "")
        }
        val listView = ListView(this)
        val items = mutableListOf<String>()
        val foundList = mutableListOf<Triple<String, String, Int>>()
        val adapter = ArrayAdapter(this, android.R.layout.simple_list_item_1, items)
        listView.adapter = adapter

        fun updateList(devs: List<Triple<String, String, Int>>) {
            foundList.clear()
            foundList.addAll(devs)
            items.clear()
            if (devs.isEmpty()) {
                items.add("Agda PC bulunamadi (manuel IP girin)")
            } else {
                devs.forEach { items.add("${it.first} (${it.second}:${it.third})") }
            }
            adapter.notifyDataSetChanged()
        }

        updateList(initialDevices)
        layout.addView(etIp)
        layout.addView(listView)

        val dialog = AlertDialog.Builder(this)
            .setTitle("PC'ye Baglan")
            .setView(layout)
            .setPositiveButton("Baglan") { _, _ ->
                val raw = etIp.text.toString().trim()
                if (raw.isNotEmpty()) {
                    val parts = raw.split(":")
                    val host = parts[0]
                    val port = parts.getOrNull(1)?.toIntOrNull() ?: 8765
                    connect(host, port)
                }
            }
            .setNeutralButton("Tara", null)
            .setNegativeButton("Iptal", null)
            .create()

        listView.setOnItemClickListener { _, _, pos, _ ->
            if (pos < foundList.size) {
                val d = foundList[pos]
                dialog.dismiss()
                connect(d.second, d.third)
            }
        }

        dialog.show()
        dialog.getButton(AlertDialog.BUTTON_NEUTRAL).setOnClickListener {
            items.clear()
            items.add("Taraniyor...")
            adapter.notifyDataSetChanged()
            discoverDevices { updateList(it) }
        }
        if (initialDevices.isEmpty()) {
            discoverDevices { updateList(it) }
        }
    }

    override fun onResume() {
        super.onResume()
        isForeground = true
        try {
            if (wifiLock == null) {
                val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
                val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    WifiManager.WIFI_MODE_FULL_LOW_LATENCY
                } else {
                    @Suppress("DEPRECATION")
                    WifiManager.WIFI_MODE_FULL_HIGH_PERF
                }
                wifiLock = wm.createWifiLock(mode, "PcRemote:LowLatency").apply {
                    setReferenceCounted(false)
                }
            }
            if (wifiLock?.isHeld == false) wifiLock?.acquire()
        } catch (_: Exception) {}
        if (!isConnected && !isConnecting) {
            consecutiveConnectFailures = 0
            attemptAutoReconnect()
        } else if (isConnected) {
            val alive = webSocket?.send(JSONObject().put("type", "get_audio").toString()) == true
            if (!alive) {
                isConnected = false
                consecutiveConnectFailures = 0
                attemptAutoReconnect()
            } else if (currentTab == 3) {
                startSystemStatusPolling()
            }
        }
        val waitingApk = pendingInstallFile
        if (waitingApk != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && packageManager.canRequestPackageInstalls()) {
            pendingInstallFile = null
            installDownloadedApk(waitingApk)
        }
    }

    override fun onPause() {
        super.onPause()
        isForeground = false
        mainHandler.removeCallbacks(autoReconnectRunnable)
        stopSystemStatusPolling()
        stopScreenStream()
        try {
            if (wifiLock?.isHeld == true) wifiLock?.release()
        } catch (_: Exception) {}
    }

    override fun onDestroy() {
        super.onDestroy()
        isForeground = false
        mainHandler.removeCallbacks(autoReconnectRunnable)
        stopSystemStatusPolling()
        senderRunning = false
        udpReady = false
        synchronized(senderLock) { senderLock.notifyAll() }
        decodeExecutor.shutdownNow()
        try { udpSocket?.close() } catch (_: Exception) {}
        webSocket?.close(1000, "destroy")
    }
}
