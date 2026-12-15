package com.aether.aether_gui

import android.app.PendingIntent
import android.appwidget.AppWidgetManager
import android.appwidget.AppWidgetProvider
import android.content.ComponentName
import android.content.Context
import android.widget.RemoteViews

// Home-screen widget: shows whether Aether's VPN is on; a tap opens the app with a toggle request.
class AetherWidget : AppWidgetProvider() {
    override fun onUpdate(context: Context, manager: AppWidgetManager, ids: IntArray) = update(context, manager, ids)

    companion object {
        fun refresh(context: Context) {
            val manager = AppWidgetManager.getInstance(context) ?: return
            val ids = manager.getAppWidgetIds(ComponentName(context, AetherWidget::class.java))
            if (ids.isNotEmpty()) update(context, manager, ids)
        }

        private fun update(context: Context, manager: AppWidgetManager, ids: IntArray) {
            val on = AetherVpn.isTunnelOwned()
            val views = RemoteViews(context.packageName, R.layout.aether_widget).apply {
                setTextViewText(R.id.widget_status, context.getString(if (on) R.string.widget_on else R.string.widget_off))
                setInt(R.id.widget_root, "setBackgroundResource", if (on) R.drawable.widget_on else R.drawable.widget_off)
                setOnClickPendingIntent(R.id.widget_root, PendingIntent.getActivity(context, 2,
                    AetherTile.launchIntent(context, MainActivity.ACTION_TOGGLE),
                    PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT))
            }
            manager.updateAppWidget(ids, views)
        }
    }
}
