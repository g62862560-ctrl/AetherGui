package com.aether.aether_gui

import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService

// Quick Settings tile. The core and its connection loop live in the Flutter app, so the tile opens the app
// with a toggle request instead of starting the VPN service itself (a TUN without a core cuts the internet).
class AetherTile : TileService() {
    override fun onStartListening() {
        qsTile?.apply {
            state = if (AetherVpn.isTunnelOwned()) Tile.STATE_ACTIVE else Tile.STATE_INACTIVE
            updateTile()
        }
    }

    override fun onClick() {
        val open = launchIntent(this, MainActivity.ACTION_TOGGLE)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            startActivityAndCollapse(PendingIntent.getActivity(this, 0, open,
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT))
        } else {
            @Suppress("DEPRECATION", "StartActivityAndCollapseDeprecated")
            startActivityAndCollapse(open)
        }
    }

    companion object {
        fun launchIntent(context: Context, action: String): Intent =
            Intent(context, MainActivity::class.java).setAction(action)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
    }
}
