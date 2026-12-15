using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Widget;
using Flora.Localization;

namespace Flora.App.Platform;

/// Home-screen quick-record widget (Issue #17): one tap launches MainActivity to start a meeting
/// immediately (or returns to the live meeting screen while listening), alongside a direct button
/// for meeting records.
[BroadcastReceiver(
    Name = "app.echonote.mobile.Platform.QuickRecordWidgetProvider",
    Exported = true,
    Label = "@string/widget_quick_record_name")]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData(AppWidgetManager.MetaDataAppwidgetProvider, Resource = "@xml/widget_quick_record_info")]
public sealed class QuickRecordWidgetProvider : AppWidgetProvider
{
    private const int RequestStartMeeting = 4101;
    private const int RequestOpenRecords = 4102;

    public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
    {
        base.OnUpdate(context, appWidgetManager, appWidgetIds);
        if (context == null || appWidgetManager == null || appWidgetIds == null || appWidgetIds.Length == 0) return;

        var listening = FloraApplication.CurrentModel?.IsListening == true;
        foreach (var id in appWidgetIds)
            appWidgetManager.UpdateAppWidget(id, BuildViews(context, listening));
    }

    public static void RefreshAll(Context context, bool isListening)
    {
        try
        {
            var appCtx = context.ApplicationContext ?? context;
            var mgr = AppWidgetManager.GetInstance(appCtx);
            if (mgr == null) return;
            var cn = new ComponentName(appCtx, Java.Lang.Class.FromType(typeof(QuickRecordWidgetProvider)));
            var ids = mgr.GetAppWidgetIds(cn);
            if (ids == null || ids.Length == 0) return;

            var views = BuildViews(appCtx, isListening);
            foreach (var id in ids)
                mgr.UpdateAppWidget(id, views);
        }
        catch (Exception e)
        {
            Log.Debug($"widget: refresh failed ({e.GetType().Name})");
        }
    }

    private static RemoteViews BuildViews(Context context, bool isListening)
    {
        var views = new RemoteViews(context.PackageName, Resource.Layout.widget_quick_record);
        views.SetInt(
            Resource.Id.widgetStartBtn,
            "setBackgroundResource",
            isListening ? Resource.Drawable.bg_widget_btn_on_air : Resource.Drawable.bg_widget_btn_primary);
        views.SetTextViewText(
            Resource.Id.widgetStartText,
            isListening ? L.T("收听中 · 点此返回") : L.T("一键开会"));

        var startIntent = new Intent(context, typeof(MainActivity));
        startIntent.SetAction(MainActivity.ActionStartMeeting);
        startIntent.SetFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        var startPending = PendingIntent.GetActivity(
            context,
            RequestStartMeeting,
            startIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        views.SetOnClickPendingIntent(Resource.Id.widgetStartBtn, startPending);

        var recordsIntent = new Intent(context, typeof(MainActivity));
        recordsIntent.SetAction(MainActivity.ActionOpenRecords);
        recordsIntent.SetFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        var recordsPending = PendingIntent.GetActivity(
            context,
            RequestOpenRecords,
            recordsIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        views.SetOnClickPendingIntent(Resource.Id.widgetRecordsBtn, recordsPending);

        return views;
    }
}
