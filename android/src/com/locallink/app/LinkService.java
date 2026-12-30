package com.locallink.app;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.content.pm.ServiceInfo;
import android.database.Cursor;
import android.media.AudioManager;
import android.net.Uri;
import android.os.Build;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.SystemClock;
import android.provider.ContactsContract;
import android.telephony.PhoneStateListener;
import android.telephony.TelephonyCallback;
import android.telephony.TelephonyManager;
import android.view.KeyEvent;
import android.widget.Toast;

import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.CopyOnWriteArrayList;

public class LinkService extends Service {
    public static final String CHANNEL_ID = "locallink_sync";
    public static final String FILE_CHANNEL_ID = "locallink_files";
    public static final String ACTION_START = "com.locallink.app.START";
    public static final String ACTION_STOP = "com.locallink.app.STOP";
    public static final String ACTION_SEND_CLIP = "com.locallink.app.SEND_CLIP";
    public static final String ACTION_CAM_START = "com.locallink.app.CAM_START";
    public static final String ACTION_CAM_STOP = "com.locallink.app.CAM_STOP";

    public interface StatusListener {
        void onStatus(boolean connected, String text);
        void onLog(String line);
    }

    private static final CopyOnWriteArrayList<StatusListener> listeners = new CopyOnWriteArrayList<>();
    private static volatile boolean connected = false;
    private static volatile boolean running = false;
    private static volatile String connectedHost = "";
    private static volatile LinkService instance;

    public static String getConnectedHost() { return connectedHost; }

    private Thread sseThread;
    private volatile HttpURLConnection activeConn;
    private CameraStreamer cameraStreamer;
    private final Handler mainHandler = new Handler(Looper.getMainLooper());
    private TelephonyManager telephonyManager;
    private Object callCallbackObj;

    public static void addListener(StatusListener l) { listeners.addIfAbsent(l); }
    public static void removeListener(StatusListener l) { listeners.remove(l); }
    public static boolean isConnected() { return connected; }
    public static boolean isRunning() { return running; }

    public static void log(String msg) {
        for (StatusListener l : listeners) l.onLog(msg);
    }

    private static void emitStatus(boolean conn, String text) {
        connected = conn;
        for (StatusListener l : listeners) l.onStatus(conn, text);
    }

    public static void startServiceCompat(Context ctx, String action) {
        Intent i = new Intent(ctx, LinkService.class);
        i.setAction(action);
        if (Build.VERSION.SDK_INT >= 26) ctx.startForegroundService(i);
        else ctx.startService(i);
    }

    @Override
    public void onCreate() {
        super.onCreate();
        instance = this;
        cameraStreamer = new CameraStreamer(this);
        ensureChannels();
        DiscoveryResponder.ensureRunning(this);
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        String action = intent != null ? intent.getAction() : ACTION_START;

        if (ACTION_STOP.equals(action)) {
            stopSelfCleanly();
            return START_NOT_STICKY;
        }

        if (ACTION_SEND_CLIP.equals(action)) {
            sendCurrentClipboard(this);
            return START_STICKY;
        }

        if (ACTION_CAM_START.equals(action)) {
            String lens = intent.getStringExtra("lens");
            promoteForeground(true, "Streaming shared camera…");
            if (cameraStreamer != null) cameraStreamer.start(lens != null ? lens : "back");
            return START_STICKY;
        }

        if (ACTION_CAM_STOP.equals(action)) {
            if (cameraStreamer != null) cameraStreamer.stop();
            promoteForeground(false, connected ? "Connected • " + Prefs.getHost(this) : "Connecting to laptop…");
            return START_STICKY;
        }

        promoteForeground(false, "Connecting to laptop…");
        if (!running) {
            running = true;
            registerCallListener();
            sseThread = new Thread(this::sseLoop, "LocalLinkSSE");
            sseThread.start();
        }
        return START_STICKY;
    }

    // Dynamically pass foreground service types so Android 14–16 never throws SecurityException
    // when CAMERA permission is not yet granted or camera is idle.
    private void promoteForeground(boolean includeCamera, String text) {
        Notification n = buildNotif(text);
        if (Build.VERSION.SDK_INT >= 29) {
            int types = ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE
                    | ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC;
            if (includeCamera && Build.VERSION.SDK_INT >= 30 &&
                    checkSelfPermission(android.Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
                types |= ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA;
            }
            try {
                startForeground(1, n, types);
            } catch (Exception e) {
                startForeground(1, n);
            }
        } else {
            startForeground(1, n);
        }
    }

    private void sseLoop() {
        while (running) {
            if (!Prefs.isConfigured(this)) {
                emitStatus(false, "Not paired");
                sleepMs(2000);
                continue;
            }
            try {
                // Try primary host (LAN/hotspot/USB) first, then automatically fall back to saved ZeroTier IP!
                String primaryHost = Prefs.getHost(this);
                String ztHost = Prefs.getZeroTierPcIp(this);
                String targetHost = null;
                boolean usingZt = false;

                if (ApiClient.pairHost(this, primaryHost)) {
                    targetHost = primaryHost;
                } else if (!ztHost.isEmpty() && !ztHost.equals(primaryHost) && ApiClient.pairHost(this, ztHost)) {
                    targetHost = ztHost;
                    usingZt = true;
                }

                if (targetHost == null) {
                    connectedHost = "";
                    emitStatus(false, "Cannot reach PC (" + primaryHost + (ztHost.isEmpty() ? "" : " / ZT " + ztHost) + ")");
                    sleepMs(3000);
                    continue;
                }
                connectedHost = targetHost;
                String modeTag = usingZt ? " (ZeroTier)" : "";

                // Pull any files PC queued before we connected & push initial audio/SMS status
                new Thread(() -> {
                    ApiClient.pullPendingOutbox(this);
                    pushAudioStatus();
                }).start();

                URL url = new URL("http://" + targetHost + ":" + Prefs.getPort(this) + "/api/events?token="
                        + java.net.URLEncoder.encode(Prefs.getToken(this), "UTF-8")
                        + "&deviceId=" + java.net.URLEncoder.encode(Prefs.getDeviceId(this), "UTF-8"));
                HttpURLConnection conn = (HttpURLConnection) url.openConnection();
                activeConn = conn;
                conn.setConnectTimeout(5000);
                conn.setReadTimeout(35000);
                conn.setRequestProperty("X-LocalLink-Token", Prefs.getToken(this));

                if (conn.getResponseCode() != 200) {
                    emitStatus(false, "Auth/HTTP error " + conn.getResponseCode());
                    conn.disconnect();
                    sleepMs(3000);
                    continue;
                }

                emitStatus(true, "Connected to " + targetHost + modeTag);
                updateNotif("Connected • " + targetHost + modeTag);
                log("Connected to PC at " + targetHost + modeTag);

                BufferedReader br = new BufferedReader(new InputStreamReader(conn.getInputStream(), StandardCharsets.UTF_8));
                String line;
                String eventName = "";
                while (running && (line = br.readLine()) != null) {
                    if (line.startsWith("event:")) {
                        eventName = line.substring(6).trim();
                    } else if (line.startsWith("data:")) {
                        String data = line.substring(5).trim();
                        handleEvent(eventName, data);
                        eventName = "";
                    }
                }
                br.close();
                conn.disconnect();
            } catch (Exception e) {
                connectedHost = "";
                if (running) {
                    emitStatus(false, "Reconnecting…");
                    updateNotif("Reconnecting to laptop…");
                }
            }
            if (running) sleepMs(2500);
        }
        connectedHost = "";
        emitStatus(false, "Disconnected");
    }

    private void handleEvent(String eventName, String data) {
        try {
            JSONObject obj = new JSONObject(data);
            if ("clipboard".equals(eventName)) {
                String text = obj.optString("text", "");
                if (!text.isEmpty()) {
                    mainHandler.post(() -> {
                        try {
                            ClipboardManager cm = (ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
                            cm.setPrimaryClip(ClipData.newPlainText("LocalLink", text));
                            Toast.makeText(this, "Clipboard synced from PC", Toast.LENGTH_SHORT).show();
                        } catch (Exception ignored) {}
                    });
                    log("Clipboard received from PC (" + text.length() + " chars)");
                }
            } else if ("file_ready".equals(eventName)) {
                String id = obj.optString("id");
                String name = obj.optString("name", "file_" + id);
                log("Receiving file: " + name);
                new Thread(() -> {
                    try {
                        Uri saved = ApiClient.downloadOutboxFile(this, id, name);
                        notifyFileReceived(this, name, saved);
                        log("Saved file: " + name);
                    } catch (Exception e) {
                        log("File download failed: " + e.getMessage());
                    }
                }).start();
            } else if ("camera_cmd".equals(eventName)) {
                String act = obj.optString("action", "stop");
                String lens = obj.optString("lens", "back");
                mainHandler.post(() -> {
                    if ("start".equals(act)) {
                        promoteForeground(true, "Streaming shared camera…");
                        cameraStreamer.start(lens);
                    } else {
                        cameraStreamer.stop();
                        promoteForeground(false, "Connected • " + Prefs.getHost(this));
                    }
                });
            } else if ("notif_reply".equals(eventName)) {
                String key = obj.optString("id", "");
                String text = obj.optString("text", "");
                if (!key.isEmpty() && !text.isEmpty()) {
                    mainHandler.post(() -> {
                        boolean ok = NotifMirrorService.sendInlineReply(this, key, text);
                        log(ok ? "Replied inline to notification" : "Notification reply unavailable");
                    });
                }
            } else if ("sms_send".equals(eventName)) {
                String address = obj.optString("address", "");
                String body = obj.optString("body", "");
                new Thread(() -> {
                    if (SmsHelper.sendSms(this, address, body)) {
                        try { Thread.sleep(700); } catch (InterruptedException ignored) {}
                        ApiClient.sendSmsThreads(this, SmsHelper.readRecentMessages(this, 120));
                    }
                }).start();
            } else if ("sms_sync".equals(eventName)) {
                new Thread(() -> ApiClient.sendSmsThreads(this, SmsHelper.readRecentMessages(this, 120))).start();
            } else if ("audio_cmd".equals(eventName)) {
                handleAudioCommand(obj);
            }
        } catch (Exception ignored) {}
    }

    private void handleAudioCommand(JSONObject obj) {
        try {
            AudioManager am = (AudioManager) getSystemService(AUDIO_SERVICE);
            if (am == null) return;
            String action = obj.optString("action", "status");
            if ("set_volume".equals(action)) {
                String stream = obj.optString("stream", "media");
                int level = obj.optInt("level", -1);
                int stType = "ring".equals(stream) ? AudioManager.STREAM_RING
                        : "alarm".equals(stream) ? AudioManager.STREAM_ALARM
                        : AudioManager.STREAM_MUSIC;
                if (level >= 0) {
                    int max = am.getStreamMaxVolume(stType);
                    am.setStreamVolume(stType, Math.min(max, Math.max(0, level)), 0);
                }
            } else if ("toggle_mute".equals(action)) {
                am.adjustStreamVolume(AudioManager.STREAM_MUSIC, AudioManager.ADJUST_TOGGLE_MUTE, 0);
            } else if ("media_key".equals(action)) {
                String key = obj.optString("key", "play_pause");
                int kc = "next".equals(key) ? KeyEvent.KEYCODE_MEDIA_NEXT
                        : "prev".equals(key) ? KeyEvent.KEYCODE_MEDIA_PREVIOUS
                        : KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE;
                long now = SystemClock.uptimeMillis();
                am.dispatchMediaKeyEvent(new KeyEvent(now, now, KeyEvent.ACTION_DOWN, kc, 0));
                am.dispatchMediaKeyEvent(new KeyEvent(now, now, KeyEvent.ACTION_UP, kc, 0));
            }
            pushAudioStatus();
        } catch (Exception e) {
            log("Audio command failed: " + e.getMessage());
        }
    }

    private void pushAudioStatus() {
        try {
            AudioManager am = (AudioManager) getSystemService(AUDIO_SERVICE);
            if (am == null) return;
            int mVol = am.getStreamVolume(AudioManager.STREAM_MUSIC);
            int mMax = am.getStreamMaxVolume(AudioManager.STREAM_MUSIC);
            int rVol = am.getStreamVolume(AudioManager.STREAM_RING);
            int rMax = am.getStreamMaxVolume(AudioManager.STREAM_RING);
            int aVol = am.getStreamVolume(AudioManager.STREAM_ALARM);
            int aMax = am.getStreamMaxVolume(AudioManager.STREAM_ALARM);
            boolean muted = Build.VERSION.SDK_INT >= 23 && am.isStreamMute(AudioManager.STREAM_MUSIC);
            ApiClient.sendAudioStatus(this, mVol, mMax, rVol, rMax, aVol, aMax, muted);
        } catch (Exception ignored) {}
    }

    public static void sendCurrentClipboard(Context ctx) {
        try {
            ClipboardManager cm = (ClipboardManager) ctx.getSystemService(CLIPBOARD_SERVICE);
            if (cm == null || !cm.hasPrimaryClip()) return;
            ClipData cd = cm.getPrimaryClip();
            if (cd != null && cd.getItemCount() > 0) {
                CharSequence cs = cd.getItemAt(0).coerceToText(ctx);
                if (cs != null && cs.length() > 0) {
                    String txt = cs.toString();
                    new Thread(() -> {
                        boolean ok = ApiClient.sendClipboard(ctx, txt);
                        log(ok ? "Clipboard sent to PC (" + txt.length() + " chars)" : "Failed to send clipboard");
                    }).start();
                }
            }
        } catch (Exception e) {
            log("Clipboard read blocked: " + e.getMessage());
        }
    }

    private void registerCallListener() {
        try {
            telephonyManager = (TelephonyManager) getSystemService(TELEPHONY_SERVICE);
            if (telephonyManager == null) return;
            if (Build.VERSION.SDK_INT >= 31) {
                TelephonyCallback cb = new CallStateCb();
                callCallbackObj = cb;
                telephonyManager.registerTelephonyCallback(getMainExecutor(), cb);
            } else {
                PhoneStateListener psl = new PhoneStateListener() {
                    @Override
                    public void onCallStateChanged(int state, String phoneNumber) {
                        onCallState(state, phoneNumber);
                    }
                };
                callCallbackObj = psl;
                telephonyManager.listen(psl, PhoneStateListener.LISTEN_CALL_STATE);
            }
        } catch (SecurityException ignored) {
            log("Call alerts need Phone permission");
        } catch (Exception ignored) {}
    }

    private class CallStateCb extends TelephonyCallback implements TelephonyCallback.CallStateListener {
        @Override
        public void onCallStateChanged(int state) {
            onCallState(state, "");
        }
    }

    private void onCallState(int state, String number) {
        String s = state == TelephonyManager.CALL_STATE_RINGING ? "RINGING"
                : state == TelephonyManager.CALL_STATE_OFFHOOK ? "OFFHOOK" : "IDLE";
        String name = lookupContactName(number);
        new Thread(() -> ApiClient.sendCallAlert(this, s, number, name)).start();
        if ("RINGING".equals(s)) log("Incoming call alert sent to PC");
    }

    private String lookupContactName(String number) {
        if (number == null || number.isEmpty()) return "";
        try {
            Uri uri = Uri.withAppendedPath(ContactsContract.PhoneLookup.CONTENT_FILTER_URI, Uri.encode(number));
            try (Cursor c = getContentResolver().query(uri, new String[]{ContactsContract.PhoneLookup.DISPLAY_NAME}, null, null, null)) {
                if (c != null && c.moveToFirst()) return c.getString(0);
            }
        } catch (Exception ignored) {}
        return "";
    }

    private void ensureChannels() {
        if (Build.VERSION.SDK_INT >= 26) {
            NotificationManager nm = getSystemService(NotificationManager.class);
            NotificationChannel ch = new NotificationChannel(CHANNEL_ID, "LocalLink Sync", NotificationManager.IMPORTANCE_LOW);
            ch.setShowBadge(false);
            nm.createNotificationChannel(ch);

            NotificationChannel fch = new NotificationChannel(FILE_CHANNEL_ID, "LocalLink Files", NotificationManager.IMPORTANCE_DEFAULT);
            nm.createNotificationChannel(fch);
        }
    }

    private Notification buildNotif(String text) {
        PendingIntent openPi = PendingIntent.getActivity(this, 0,
                new Intent(this, MainActivity.class), PendingIntent.FLAG_IMMUTABLE);
        PendingIntent clipPi = PendingIntent.getService(this, 1,
                new Intent(this, LinkService.class).setAction(ACTION_SEND_CLIP), PendingIntent.FLAG_IMMUTABLE);
        PendingIntent stopPi = PendingIntent.getService(this, 2,
                new Intent(this, LinkService.class).setAction(ACTION_STOP), PendingIntent.FLAG_IMMUTABLE);

        boolean isConnected = text != null && text.toLowerCase(java.util.Locale.ROOT).startsWith("connected");
        String title = isConnected ? "Connected" : "Local Sync";
        String body = (text == null || text.isEmpty()) ? "Local Wi-Fi / Hotspot / USB only" : text;

        Notification.Builder b = Build.VERSION.SDK_INT >= 26
                ? new Notification.Builder(this, CHANNEL_ID)
                : new Notification.Builder(this);
        b.setContentTitle(title)
                .setContentText(body)
                .setSmallIcon(R.drawable.ic_stat_locallink)
                .setColor(android.graphics.Color.parseColor("#3B82F6"))
                .setContentIntent(openPi)
                .setOngoing(true)
                .setOnlyAlertOnce(true)
                .setShowWhen(false)
                .setLocalOnly(true)
                .setCategory(Notification.CATEGORY_SERVICE)
                .setVisibility(Notification.VISIBILITY_PUBLIC)
                .addAction(new Notification.Action.Builder(null, "Send Clip", clipPi).build())
                .addAction(new Notification.Action.Builder(null, "Disconnect", stopPi).build());
        return b.build();
    }

    private void updateNotif(String text) {
        try {
            NotificationManager nm = getSystemService(NotificationManager.class);
            nm.notify(1, buildNotif(text));
        } catch (Exception ignored) {}
    }

    public static void notifyFileReceived(Context ctx, String name, Uri uri) {
        try {
            NotificationManager nm = ctx.getSystemService(NotificationManager.class);
            Intent view = new Intent(Intent.ACTION_VIEW);
            view.setData(uri);
            view.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
            PendingIntent pi = PendingIntent.getActivity(ctx, name.hashCode(), view, PendingIntent.FLAG_IMMUTABLE);
            Notification.Builder b = Build.VERSION.SDK_INT >= 26
                    ? new Notification.Builder(ctx, FILE_CHANNEL_ID)
                    : new Notification.Builder(ctx);
            nm.notify(name.hashCode() & 0x7FFF, b.setContentTitle("Received from PC")
                    .setContentText(name)
                    .setSmallIcon(android.R.drawable.stat_sys_download_done)
                    .setContentIntent(pi)
                    .setAutoCancel(true)
                    .build());
        } catch (Exception ignored) {}
    }

    public static void notifyPairingInvite(Context ctx, String host, int port, String token, String pcName) {
        try {
            NotificationManager nm = ctx.getSystemService(NotificationManager.class);
            Intent open = new Intent(ctx, MainActivity.class);
            open.putExtra("invite_host", host);
            open.putExtra("invite_port", port);
            open.putExtra("invite_token", token);
            open.putExtra("invite_pc", pcName);
            open.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_SINGLE_TOP);
            PendingIntent pi = PendingIntent.getActivity(ctx, 99, open, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
            Notification.Builder b = Build.VERSION.SDK_INT >= 26
                    ? new Notification.Builder(ctx, FILE_CHANNEL_ID)
                    : new Notification.Builder(ctx);
            nm.notify(99, b.setContentTitle("Pair with " + pcName + "?")
                    .setContentText("Tap to confirm pairing with " + host + ":" + port)
                    .setSmallIcon(R.drawable.ic_stat_locallink)
                    .setColor(android.graphics.Color.parseColor("#3B82F6"))
                    .setContentIntent(pi)
                    .setAutoCancel(true)
                    .build());
        } catch (Exception ignored) {}
    }

    private void stopSelfCleanly() {
        running = false;
        if (cameraStreamer != null) cameraStreamer.stop();
        try { if (activeConn != null) activeConn.disconnect(); } catch (Exception ignored) {}
        if (telephonyManager != null && callCallbackObj != null) {
            try {
                if (Build.VERSION.SDK_INT >= 31)
                    telephonyManager.unregisterTelephonyCallback((TelephonyCallback) callCallbackObj);
                else
                    telephonyManager.listen((PhoneStateListener) callCallbackObj, PhoneStateListener.LISTEN_NONE);
            } catch (Exception ignored) {}
        }
        emitStatus(false, "Disconnected");
        stopForeground(true);
        stopSelf();
    }

    private static void sleepMs(long ms) {
        try { Thread.sleep(ms); } catch (InterruptedException ignored) {}
    }

    @Override
    public void onDestroy() {
        running = false;
        if (cameraStreamer != null) cameraStreamer.stop();
        instance = null;
        super.onDestroy();
    }

    @Override
    public IBinder onBind(Intent intent) { return null; }
}
