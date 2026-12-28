package com.aether.aether_gui

import android.content.BroadcastReceiver
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.Uri
import android.telephony.SubscriptionManager
import android.telephony.TelephonyManager
import android.os.Bundle
import android.net.VpnService
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import android.provider.Settings
import android.util.Log
import io.flutter.embedding.android.FlutterActivity
import io.flutter.embedding.engine.FlutterEngine
import io.flutter.plugin.common.MethodChannel
import java.io.File
import java.net.Inet4Address

class MainActivity : FlutterActivity() {
    private var pendingConsent: Pair<Intent, MethodChannel.Result>? = null
    // Connect/disconnect asked for by the tile, a shortcut or the widget; Dart takes it when it is ready.
    private var launchAction: String? = null
    private var pendingStart: MethodChannel.Result? = null
    private var pendingStop: MethodChannel.Result? = null
    private var channel: MethodChannel? = null
    private var receiverRegistered = false
    // The real Wi-Fi or mobile network. Android reports our own VPN as this app's default network even though
    // the app is excluded from it, so counting VPNs here would restart the session each time the TUN opens.
    private var lastNetwork: Network? = null
    // Which network that was; kept while offline, so a switch with a gap in between is still noticed.
    private var lastNetworkId: String? = null
    private val networkCallback = object : ConnectivityManager.NetworkCallback() {
        override fun onAvailable(network: Network) {
            val capabilities = getSystemService(ConnectivityManager::class.java).getNetworkCapabilities(network)
            if (capabilities?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true) return
            val previous = lastNetwork
            lastNetwork = network
            val previousId = lastNetworkId
            val id = networkId()
            lastNetworkId = id
            // Back after an outage: the same network is left to the core, which reconnects on its own.
            val changed = if (previous != null) previous != network else previousId != null && (id.isEmpty() || id != previousId)
            if (changed) runOnUiThread { channel?.invokeMethod("networkChanged", null) }
        }

        override fun onLost(network: Network) {
            if (network == lastNetwork) lastNetwork = null
        }
    }
    private var networkWatched = false
    private val vpnReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            if (intent?.action != AetherVpn.VPN_STATE_CHANGED) return
            val state = intent.getStringExtra(AetherVpn.EXTRA_STATE)
            val owned = intent.getBooleanExtra(AetherVpn.EXTRA_OWNED, false)
            val error = intent.getStringExtra(AetherVpn.EXTRA_ERROR)
            val stopSucceeded = intent.getBooleanExtra(AetherVpn.EXTRA_STOP_SUCCEEDED, true)
            channel?.invokeMethod("vpnState", hashMapOf(
                "state" to state,
                "owned" to owned,
                "error" to error,
                "reason" to intent.getStringExtra(AetherVpn.EXTRA_REASON),
            ))
            when {
                state == "connected" && owned -> completePendingStart(true)
                state == "error" -> {
                    completePendingStart(false, error)
                    completePendingStop(false, error)
                }
                state == "disconnected" -> {
                    completePendingStart(false, "VPN stopped before it was ready")
                    completePendingStop(stopSucceeded, error)
                }
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        takeLaunchIntent(intent)
        super.onCreate(savedInstanceState)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        if (takeLaunchIntent(intent)) channel?.invokeMethod("launchAction", null)
    }

    private fun takeLaunchIntent(intent: Intent?): Boolean {
        // Reopening from Recents replays the intent that started the task: not a new request.
        if (intent == null || intent.flags and Intent.FLAG_ACTIVITY_LAUNCHED_FROM_HISTORY != 0) return false
        val action = intent.action?.takeIf { it in LAUNCH_ACTIONS } ?: return false
        launchAction = action.substringAfterLast('.')
        return true
    }

    override fun configureFlutterEngine(flutterEngine: FlutterEngine) {
        super.configureFlutterEngine(flutterEngine)
        channel = MethodChannel(flutterEngine.dartExecutor.binaryMessenger, "aether").also { methodChannel ->
            if (!networkWatched) networkWatched = try {
                val manager = getSystemService(ConnectivityManager::class.java)
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                    // A NetworkRequest excludes VPNs by default, so Wi-Fi/mobile switches still show under our TUN.
                    val request = NetworkRequest.Builder().addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET).build()
                    manager.registerBestMatchingNetworkCallback(request, networkCallback, Handler(Looper.getMainLooper()))
                } else {
                    // shortcut: a switch under an active VPN can go unseen on Android 10-11; upgrade when minSdk is 31
                    manager.registerDefaultNetworkCallback(networkCallback)
                }
                true
            } catch (e: Exception) {
                Log.w("MainActivity", "network watcher unavailable: ${e.message}")
                false
            }
            methodChannel.setMethodCallHandler { call, result ->
                when (call.method) {
                "dirs" -> result.success(listOf(applicationInfo.nativeLibraryDir, filesDir.path))
                "appVersion" -> result.success(packageManager.getPackageInfo(packageName, 0).versionName)
                "vpnActive" -> result.success(AetherVpn.isTunnelOwned())
                "vpnSettings" -> {
                    startActivity(Intent(Settings.ACTION_VPN_SETTINGS))
                    result.success(null)
                }
                "deviceInfo" -> result.success(
                    listOf(Build.MANUFACTURER, Build.BRAND, Build.VERSION.SDK_INT.toString(), Build.VERSION.RELEASE)
                )
                "batteryIgnored" -> result.success(
                    (getSystemService(POWER_SERVICE) as PowerManager).isIgnoringBatteryOptimizations(packageName)
                )
                "openSetting" -> result.success(openSetting(call.arguments as String))
                "openUrl" -> {
                    startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(call.arguments as String)))
                    result.success(null)
                }
                "takeLaunchAction" -> {
                    result.success(launchAction)
                    launchAction = null
                }
                // This app is outside its own VPN, so this is the real Wi-Fi or mobile network.
                "networkAvailable" -> result.success(
                    getSystemService(ConnectivityManager::class.java).activeNetwork != null
                )
                "networkId" -> result.success(networkId())
                "vpnStats" -> result.success(AetherVpn.stats()?.toList())
                "installedApps" -> result.success(installedApps())
                "vpnPause" -> beginVpnStop(result, AetherVpn.PAUSE)
                "vpnStart" -> {
                    val args = call.arguments as? Map<*, *>
                    val port = args?.get("port") as? Int
                    val start = Intent(this, AetherVpn::class.java)
                        .putExtra(AetherVpn.EXTRA_PORT, port ?: 0)
                        .putExtra(AetherVpn.EXTRA_INCLUDE, args?.get("include") == true)
                        .putExtra(AetherVpn.EXTRA_APPS, (args?.get("apps") as? List<*>).orEmpty()
                            .filterIsInstance<String>().toTypedArray())
                    if (port == null || port !in 1..65535) {
                        result.error("invalid_port", "SOCKS port must be between 1 and 65535", null)
                    } else if (AetherVpn.isTunnelOwned()) {
                        result.success(true)
                    } else {
                        val consent = VpnService.prepare(this)
                        if (consent == null) beginVpnStart(start, result)
                        else {
                            pendingConsent?.second?.success(false)
                            pendingConsent = start to result
                            try {
                                startActivityForResult(consent, VPN_CONSENT)
                            } catch (e: Exception) {
                                pendingConsent = null
                                result.error("vpn_consent", e.message ?: "Unable to request VPN consent", null)
                            }
                        }
                    }
                }
                "keepAlive" -> result.success(dispatchService(Intent(this, AetherVpn::class.java)
                    .setAction(AetherVpn.KEEP_ALIVE)))
                "vpnStop" -> beginVpnStop(result)
                else -> result.notImplemented()
            }
            }
        }
        if (!receiverRegistered) {
            val filter = IntentFilter(AetherVpn.VPN_STATE_CHANGED)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                registerReceiver(vpnReceiver, filter, RECEIVER_NOT_EXPORTED)
            } else {
                @Suppress("UnspecifiedRegisterReceiverFlag")
                registerReceiver(vpnReceiver, filter)
            }
            receiverRegistered = true
        }
    }

    override fun cleanUpFlutterEngine(flutterEngine: FlutterEngine) {
        if (networkWatched) {
            runCatching { getSystemService(ConnectivityManager::class.java).unregisterNetworkCallback(networkCallback) }
            networkWatched = false
            lastNetwork = null
            lastNetworkId = null
        }
        if (receiverRegistered) {
            unregisterReceiver(vpnReceiver)
            receiverRegistered = false
        }
        pendingConsent?.second?.success(false)
        pendingConsent = null
        completePendingStart(false, "Flutter engine closed")
        completePendingStop(false, "Flutter engine closed")
        // The core and its connection loop die with this engine; a TUN left behind would
        // route every app into a closed SOCKS port and cut the phone's internet.
        if (AetherVpn.isTunnelOwned() &&
            !dispatchService(Intent(this, AetherVpn::class.java).setAction(AetherVpn.STOP))) {
            Log.e("MainActivity", "could not stop the VPN left by a closed Flutter engine")
        }
        stopOrphanedCore()
        channel?.setMethodCallHandler(null)
        channel = null
        super.cleanUpFlutterEngine(flutterEngine)
    }

    // Dart's dispose does not run when the engine is destroyed, so the core it started would keep running
    // unowned. Same rules as Dart's killStale: only a PID whose cmdline is libaether; SIGTERM, then SIGKILL.
    // Psiphon exits with a gracefully stopped core; one orphaned by SIGKILL is stopped at the next connect.
    private fun stopOrphanedCore() {
        val pid = try { File(filesDir, "core.pid").readText().trim().toInt() } catch (_: Exception) { return }
        fun ours() = try { File("/proc/$pid/cmdline").readText().contains("libaether") } catch (_: Exception) { false }
        if (!ours()) return
        Log.i("MainActivity", "stopping core $pid left by a closed Flutter engine")
        android.os.Process.sendSignal(pid, 15)
        Thread {
            repeat(20) { if (!ours()) return@Thread; Thread.sleep(100) }
            if (ours()) android.os.Process.sendSignal(pid, 9)
        }.start()
    }

    // Tells networks apart without extra permissions: the data SIM's operator code, or the Wi-Fi router and its DNS.
    private fun networkId(): String {
        val manager = getSystemService(ConnectivityManager::class.java)
        val network = lastNetwork ?: manager.activeNetwork ?: return ""
        if (manager.getNetworkCapabilities(network)?.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) == true) {
            val sim = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) SubscriptionManager.getActiveDataSubscriptionId()
                else SubscriptionManager.getDefaultDataSubscriptionId()
            val phone = getSystemService(TelephonyManager::class.java)
            return "cell:" + (if (SubscriptionManager.isValidSubscriptionId(sim)) phone.createForSubscriptionId(sim) else phone).simOperator
        }
        val link = manager.getLinkProperties(network) ?: return ""
        val router = link.routes.filter { it.isDefaultRoute }.mapNotNull { it.gateway }.filterIsInstance<Inet4Address>()
        val dns = link.dnsServers.filterIsInstance<Inet4Address>()
        return if (router.isEmpty()) "" else "lan:" + (router + dns).mapNotNull { it.hostAddress }.joinToString(",")
    }

    // Opens a system screen; false when this device has no such screen (the caller falls back).
    private fun openSetting(kind: String): Boolean {
        val intents = when (kind) {
            "battery" -> listOf(Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS))
            "saver" -> listOf(Intent(Settings.ACTION_BATTERY_SAVER_SETTINGS))
            "app" -> listOf(
                Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:$packageName")),
            )
            // OEM screens are unofficial and move between versions, so try each known one.
            "oem" -> OEM_SCREENS.map { (pkg, cls) -> Intent().setComponent(ComponentName(pkg, cls)) }
            else -> emptyList()
        }
        for (intent in intents) {
            try {
                startActivity(intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                return true
            } catch (_: Exception) {
            }
        }
        return false
    }

    private fun installedApps(): List<List<String>> {
        val launcher = Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER)
        return packageManager.queryIntentActivities(launcher, 0)
            .map { it.activityInfo.packageName to it.loadLabel(packageManager).toString() }
            .filter { it.first != packageName }
            .distinctBy { it.first }
            .sortedBy { it.second.lowercase() }
            .map { listOf(it.first, it.second) }
    }

    private fun beginVpnStart(start: Intent, result: MethodChannel.Result) {
        pendingStart?.success(false)
        pendingStart = result
        if (!dispatchService(start)) completePendingStart(false, "Unable to start the VPN service")
    }

    private fun completePendingStart(success: Boolean, error: String? = null) {
        val result = pendingStart ?: return
        pendingStart = null
        if (success) result.success(true)
        else if (error != null) result.error("vpn_start", error, null)
        else result.success(false)
    }

    private fun beginVpnStop(result: MethodChannel.Result, action: String = AetherVpn.STOP) {
        // A late consent result must not start the VPN for an expired SNI attempt.
        pendingConsent?.second?.success(false)
        pendingConsent = null
        completePendingStart(false)
        pendingStop?.success(false)
        pendingStop = result
        if (!dispatchService(Intent(this, AetherVpn::class.java).setAction(action))) {
            completePendingStop(false, "Unable to stop the VPN service")
        }
    }

    private fun completePendingStop(success: Boolean, error: String? = null) {
        val result = pendingStop ?: return
        pendingStop = null
        if (success) result.success(true)
        else result.error("vpn_stop", error ?: "Native VPN teardown failed", null)
    }

    private fun dispatchService(intent: Intent): Boolean = try {
        startService(intent) != null
    } catch (_: Exception) {
        false
    }

    @Deprecated("Deprecated in Java")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode != VPN_CONSENT) return
        val (start, result) = pendingConsent ?: return
        pendingConsent = null
        if (resultCode == RESULT_OK) beginVpnStart(start, result)
        else result.success(false)
    }

    companion object {
        const val VPN_CONSENT = 1
        const val ACTION_CONNECT = "com.aether.aether_gui.action.connect"
        const val ACTION_DISCONNECT = "com.aether.aether_gui.action.disconnect"
        const val ACTION_TOGGLE = "com.aether.aether_gui.action.toggle"
        private val LAUNCH_ACTIONS = setOf(ACTION_CONNECT, ACTION_DISCONNECT, ACTION_TOGGLE)
        private val OEM_SCREENS = listOf(
            "com.miui.securitycenter" to "com.miui.permcenter.autostart.AutoStartManagementActivity",
            "com.huawei.systemmanager" to "com.huawei.systemmanager.startupmgr.ui.StartupNormalAppListActivity",
            "com.huawei.systemmanager" to "com.huawei.systemmanager.optimize.process.ProtectActivity",
            "com.coloros.safecenter" to "com.coloros.safecenter.permission.startup.StartupAppListActivity",
            "com.coloros.safecenter" to "com.coloros.safecenter.startupapp.StartupAppListActivity",
            "com.oppo.safe" to "com.oppo.safe.permission.startup.StartupAppListActivity",
            "com.vivo.permissionmanager" to "com.vivo.permissionmanager.activity.BgStartUpManagerActivity",
            "com.iqoo.secure" to "com.iqoo.secure.ui.phoneoptimize.AddWhiteListActivity",
            "com.samsung.android.lool" to "com.samsung.android.sm.battery.ui.BatteryActivity",
            "com.oneplus.security" to "com.oneplus.security.chainlaunch.view.ChainLaunchAppListActivity",
        )
    }
}
