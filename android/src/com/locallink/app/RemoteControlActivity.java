package com.locallink.app;

import android.app.Activity;
import android.app.AlertDialog;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.os.Build;
import android.os.Bundle;
import android.os.Environment;
import android.os.Handler;
import android.os.Looper;
import android.view.Gravity;
import android.view.MotionEvent;
import android.view.View;
import android.view.ViewGroup;
import android.widget.Button;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.HorizontalScrollView;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.SeekBar;
import android.widget.TextView;
import android.widget.Toast;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedInputStream;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.HttpURLConnection;
import java.net.InetAddress;
import java.net.URL;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.util.Locale;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * 100% local-only Wi-Fi/Hotspot PC Remote for LocalLink:
 * Touchpad Mouse, Keyboard, Numpad, F1-F12, Shortcuts, Media & Presentation Remote,
 * PC File Explorer, Task Manager, On-Demand Screen Preview, and Guarded Power Controls.
 * Zero game controllers, zero ads, zero telemetry, zero external servers.
 */
public class RemoteControlActivity extends Activity {

    private static final int UDP_PORT = 48769;
    private static final int BG_DARK = Color.parseColor("#0D1117");
    private static final int BG_CARD = Color.parseColor("#161F2E");
    private static final int BG_INPUT = Color.parseColor("#0B0F15");
    private static final int BORDER = Color.parseColor("#263348");
    private static final int ACCENT = Color.parseColor("#3B82F6");
    private static final int GREEN = Color.parseColor("#10B981");
    private static final int DANGER = Color.parseColor("#991B1B");
    private static final int TEXT_PRI = Color.parseColor("#F1F5F9");
    private static final int TEXT_MUTED = Color.parseColor("#94A3B8");

    private final ExecutorService udpExec = Executors.newSingleThreadExecutor();
    private final ExecutorService httpExec = Executors.newSingleThreadExecutor();
    private final Handler mainHandler = new Handler(Looper.getMainLooper());
    private DatagramSocket udpSocket;
    private InetAddress targetAddr;
    private String token = "";

    private FrameLayout contentHost;
    private final View[] tabViews = new View[7];
    private final Button[] tabBtns = new Button[7];
    private int activeTab = 0;

    // Touchpad state
    private float sensitivity = 1.6f;
    private float lastX, lastY, accumX, accumY;
    private long downTimeMs, lastTapUpMs, lastMoveSendMs, lastScrollSendMs;
    private float downX, downY;
    private boolean movedSinceDown, isDragging, twoFingerActive;
    private float lastTwoY;

    // Files / Tasks / Screen state
    private String currentPcPath = "drives";
    private String parentPcPath = "";
    private LinearLayout filesListContainer;
    private TextView filesPathLabel;
    private LinearLayout tasksListContainer;
    private ImageView screenView;
    private TextView screenStatus;
    private boolean screenPolling = false;
    private final java.util.concurrent.atomic.AtomicBoolean screenInFlight = new java.util.concurrent.atomic.AtomicBoolean(false);

    private final Runnable screenTick = new Runnable() {
        @Override public void run() {
            if (!screenPolling || activeTab != 5) return;
            fetchScreenFrame();
            mainHandler.postDelayed(this, 650);
        }
    };

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        token = Prefs.getToken(this).trim().toUpperCase(Locale.ROOT);
        initUdpTarget();
        buildUi();
        selectTab(0);
    }

    private void initUdpTarget() {
        final String host = Prefs.activeHost(this);
        udpExec.execute(() -> {
            try {
                if (udpSocket == null || udpSocket.isClosed()) {
                    udpSocket = new DatagramSocket();
                }
                if (host != null && !host.trim().isEmpty()) {
                    targetAddr = InetAddress.getByName(host.trim());
                }
            } catch (Exception ignored) {}
        });
    }

    private void sendUdp(final String cmd) {
        if (token.isEmpty() || cmd == null || cmd.isEmpty()) return;
        udpExec.execute(() -> {
            try {
                if (udpSocket == null || udpSocket.isClosed()) udpSocket = new DatagramSocket();
                if (targetAddr == null) {
                    String host = Prefs.activeHost(this);
                    if (host == null || host.trim().isEmpty()) return;
                    targetAddr = InetAddress.getByName(host.trim());
                }
                byte[] data = (token + "|" + cmd).getBytes(StandardCharsets.UTF_8);
                if (data.length > 2048) return;
                udpSocket.send(new DatagramPacket(data, data.length, targetAddr, UDP_PORT));
            } catch (Exception ignored) {}
        });
    }

    private void buildUi() {
        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setBackgroundColor(BG_DARK);

        // Edge-to-edge WindowInsets for Android 15/16, notches, landscape nav bars
        root.setOnApplyWindowInsetsListener((v, insets) -> {
            int l = 0, t = 0, r = 0, b = 0;
            if (Build.VERSION.SDK_INT >= 30) {
                android.graphics.Insets sys = insets.getInsets(
                        android.view.WindowInsets.Type.systemBars() | android.view.WindowInsets.Type.displayCutout());
                l = sys.left; t = sys.top; r = sys.right; b = sys.bottom;
            } else {
                l = insets.getSystemWindowInsetLeft();
                t = insets.getSystemWindowInsetTop();
                r = insets.getSystemWindowInsetRight();
                b = insets.getSystemWindowInsetBottom();
            }
            root.setPadding(l, t, r, b);
            return insets;
        });

        // Header bar
        LinearLayout header = new LinearLayout(this);
        header.setOrientation(LinearLayout.HORIZONTAL);
        header.setGravity(Gravity.CENTER_VERTICAL);
        header.setPadding(dp(12), dp(8), dp(12), dp(6));

        Button backBtn = smallBtn("←", BG_CARD, true);
        backBtn.setOnClickListener(v -> finish());
        header.addView(backBtn, new LinearLayout.LayoutParams(dp(40), dp(36)));

        LinearLayout titleCol = new LinearLayout(this);
        titleCol.setOrientation(LinearLayout.VERTICAL);
        titleCol.setPadding(dp(10), 0, 0, 0);
        titleCol.addView(text("PC Remote", 18, TEXT_PRI, true));
        titleCol.addView(text(Prefs.activeHost(this) + " • Local / ZeroTier (0 trackers)", 10.5f, GREEN, false));
        header.addView(titleCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        root.addView(header);

        // Scrollable tab strip (fits 320dp small phones & tablets!)
        HorizontalScrollView tabScroll = new HorizontalScrollView(this);
        tabScroll.setHorizontalScrollBarEnabled(false);
        LinearLayout tabRow = new LinearLayout(this);
        tabRow.setOrientation(LinearLayout.HORIZONTAL);
        tabRow.setPadding(dp(10), dp(2), dp(10), dp(6));
        String[] titles = {"Mouse", "Keys", "Media/PPT", "Files", "Tasks", "Screen", "Power"};
        for (int i = 0; i < titles.length; i++) {
            final int idx = i;
            Button b = smallBtn(titles[i], BG_CARD, true);
            b.setPadding(dp(12), dp(6), dp(12), dp(6));
            b.setOnClickListener(v -> selectTab(idx));
            LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, dp(36));
            lp.rightMargin = dp(6);
            tabBtns[i] = b;
            tabRow.addView(b, lp);
        }
        tabScroll.addView(tabRow);
        root.addView(tabScroll);

        // Content host
        contentHost = new FrameLayout(this);
        tabViews[0] = buildTouchpadTab();
        tabViews[1] = buildKeysTab();
        tabViews[2] = buildMediaPptTab();
        tabViews[3] = buildFilesTab();
        tabViews[4] = buildTasksTab();
        tabViews[5] = buildScreenTab();
        tabViews[6] = buildPowerTab();

        for (View v : tabViews) {
            v.setVisibility(View.GONE);
            contentHost.addView(v, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));
        }
        root.addView(contentHost, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));
        setContentView(root);
    }

    private void selectTab(int idx) {
        activeTab = idx;
        for (int i = 0; i < tabViews.length; i++) {
            tabViews[i].setVisibility(i == idx ? View.VISIBLE : View.GONE);
            tabBtns[i].setBackground(round(i == idx ? ACCENT : BG_CARD, i == idx ? ACCENT : BORDER, 8));
        }
        if (idx == 3) loadPcDirectory(currentPcPath);
        if (idx == 4) loadPcTasks();
        if (idx != 5) {
            screenPolling = false;
            mainHandler.removeCallbacks(screenTick);
        }
    }

    // ---- 1. TOUCHPAD MOUSE TAB ----
    private View buildTouchpadTab() {
        LinearLayout col = new LinearLayout(this);
        col.setOrientation(LinearLayout.VERTICAL);
        col.setPadding(dp(12), dp(6), dp(12), dp(12));

        // Trackpad surface
        FrameLayout pad = new FrameLayout(this);
        pad.setBackground(round(BG_CARD, BORDER, 16));
        TextView hint = text("1 finger: move  •  Tap: left click  •  Double-tap & drag: drag\n2 fingers: tap = right click, drag = scroll", 11.5f, TEXT_MUTED, false);
        hint.setGravity(Gravity.CENTER);
        hint.setPadding(dp(14), dp(14), dp(14), dp(14));
        pad.addView(hint, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT, Gravity.CENTER));
        pad.setOnTouchListener(this::handleTouchpadEvent);
        col.addView(pad, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));

        // Left / Middle / Right click buttons
        LinearLayout clicks = new LinearLayout(this);
        clicks.setOrientation(LinearLayout.HORIZONTAL);
        Button leftBtn = smallBtn("Left Click", BG_INPUT, true);
        leftBtn.setOnClickListener(v -> sendUdp("C L"));
        Button midBtn = smallBtn("Mid", BG_INPUT, true);
        midBtn.setOnClickListener(v -> sendUdp("C M"));
        Button rightBtn = smallBtn("Right Click", BG_INPUT, true);
        rightBtn.setOnClickListener(v -> sendUdp("C R"));
        LinearLayout.LayoutParams clp = new LinearLayout.LayoutParams(0, dp(48), 1f);
        clp.topMargin = dp(10);
        clp.rightMargin = dp(6);
        clicks.addView(leftBtn, clp);
        LinearLayout.LayoutParams mlp = new LinearLayout.LayoutParams(dp(70), dp(48));
        mlp.topMargin = dp(10);
        mlp.rightMargin = dp(6);
        clicks.addView(midBtn, mlp);
        LinearLayout.LayoutParams rlp = new LinearLayout.LayoutParams(0, dp(48), 1f);
        rlp.topMargin = dp(10);
        clicks.addView(rightBtn, rlp);
        col.addView(clicks);

        // Speed slider
        LinearLayout speedRow = new LinearLayout(this);
        speedRow.setOrientation(LinearLayout.HORIZONTAL);
        speedRow.setGravity(Gravity.CENTER_VERTICAL);
        speedRow.setPadding(dp(4), dp(8), dp(4), dp(2));
        TextView spdLbl = text("Speed: 1.6x", 11.5f, TEXT_MUTED, false);
        SeekBar bar = new SeekBar(this);
        bar.setMax(30); // 0.5 .. 3.5
        bar.setProgress(11);
        bar.setOnSeekBarChangeListener(new SeekBar.OnSeekBarChangeListener() {
            @Override public void onProgressChanged(SeekBar s, int p, boolean u) {
                sensitivity = 0.5f + p * 0.1f;
                spdLbl.setText(String.format(Locale.US, "Speed: %.1fx", sensitivity));
            }
            @Override public void onStartTrackingTouch(SeekBar s) {}
            @Override public void onStopTrackingTouch(SeekBar s) {}
        });
        speedRow.addView(spdLbl, new LinearLayout.LayoutParams(dp(84), ViewGroup.LayoutParams.WRAP_CONTENT));
        speedRow.addView(bar, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        col.addView(speedRow);

        // Quick inline type bar
        col.addView(buildTypeRow(), matchLp(dp(6), 0));
        return col;
    }

    private boolean handleTouchpadEvent(View v, MotionEvent e) {
        int action = e.getActionMasked();
        int count = e.getPointerCount();
        long now = System.currentTimeMillis();

        if (count >= 2) {
            float avgY = (e.getY(0) + e.getY(1)) * 0.5f;
            if (!twoFingerActive) {
                twoFingerActive = true;
                movedSinceDown = false;
                lastTwoY = avgY;
                downTimeMs = now;
            } else if (action == MotionEvent.ACTION_MOVE) {
                float dy = avgY - lastTwoY;
                lastTwoY = avgY;
                if (Math.abs(dy) > 1.5f) {
                    movedSinceDown = true;
                    if (now - lastScrollSendMs >= 20) {
                        int wheel = Math.round(dy * 2.8f);
                        if (wheel != 0) sendUdp("W 0 " + wheel);
                        lastScrollSendMs = now;
                    }
                }
            }
            if (action == MotionEvent.ACTION_POINTER_UP && !movedSinceDown && (now - downTimeMs) < 280) {
                sendUdp("C R");
            }
            return true;
        }

        switch (action) {
            case MotionEvent.ACTION_DOWN:
                twoFingerActive = false;
                lastX = e.getX();
                lastY = e.getY();
                downX = lastX;
                downY = lastY;
                accumX = 0f;
                accumY = 0f;
                downTimeMs = now;
                movedSinceDown = false;
                if (now - lastTapUpMs < 240) {
                    isDragging = true;
                    sendUdp("D L");
                }
                break;
            case MotionEvent.ACTION_MOVE:
                if (twoFingerActive) break;
                float dx = (e.getX() - lastX) * sensitivity;
                float dy = (e.getY() - lastY) * sensitivity;
                lastX = e.getX();
                lastY = e.getY();
                if (Math.hypot(lastX - downX, lastY - downY) > 7) movedSinceDown = true;
                accumX += dx;
                accumY += dy;
                // Throttle UDP to ~120Hz max while preserving fractional sub-pixel movement
                if (now - lastMoveSendMs >= 8) {
                    int mx = Math.round(accumX);
                    int my = Math.round(accumY);
                    if (mx != 0 || my != 0) {
                        accumX -= mx;
                        accumY -= my;
                        sendUdp("M " + mx + " " + my);
                        lastMoveSendMs = now;
                    }
                }
                break;
            case MotionEvent.ACTION_UP:
            case MotionEvent.ACTION_CANCEL:
                if (isDragging) {
                    sendUdp("U L");
                    isDragging = false;
                } else if (!twoFingerActive && !movedSinceDown && (now - downTimeMs) < 260) {
                    sendUdp("C L");
                    lastTapUpMs = now;
                }
                twoFingerActive = false;
                break;
        }
        return true;
    }

    private LinearLayout buildTypeRow() {
        LinearLayout row = new LinearLayout(this);
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setGravity(Gravity.CENTER_VERTICAL);
        EditText input = new EditText(this);
        input.setHint("Type text to send to PC…");
        input.setHintTextColor(TEXT_MUTED);
        input.setTextColor(TEXT_PRI);
        input.setTextSize(13f);
        input.setSingleLine(true);
        input.setPadding(dp(12), dp(9), dp(12), dp(9));
        input.setBackground(round(BG_INPUT, BORDER, 8));
        Button send = smallBtn("Send", ACCENT, false);
        send.setOnClickListener(v -> {
            String s = input.getText().toString();
            if (!s.isEmpty()) {
                sendUdp("T " + s);
                input.setText("");
            }
        });
        row.addView(input, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        LinearLayout.LayoutParams slp = new LinearLayout.LayoutParams(dp(68), dp(40));
        slp.leftMargin = dp(6);
        row.addView(send, slp);
        return row;
    }

    // ---- 2. KEYBOARD / SHORTCUTS / NUMPAD / F1-F12 TAB ----
    private View buildKeysTab() {
        ScrollView sv = new ScrollView(this);
        LinearLayout col = new LinearLayout(this);
        col.setOrientation(LinearLayout.VERTICAL);
        col.setPadding(dp(12), dp(6), dp(12), dp(24));

        col.addView(buildTypeRow(), matchLp(0, dp(10)));

        col.addView(sectionLabel("QUICK KEYS"));
        col.addView(keyGrid(new String[][]{
                {"Esc", "ESC"}, {"Tab", "TAB"}, {"Bksp", "BACK"}, {"Del", "DEL"}, {"Enter", "ENTER"}, {"Space", "SPACE"}
        }, 3));

        col.addView(sectionLabel("ARROWS"));
        col.addView(keyGrid(new String[][]{
                {"Home", "HOME"}, {"↑", "UP"}, {"PgUp", "PGUP"},
                {"←", "LEFT"}, {"↓", "DOWN"}, {"→", "RIGHT"},
                {"End", "END"}, {"PgDn", "PGDN"}
        }, 3));

        col.addView(sectionLabel("SHORTCUTS"));
        col.addView(keyGrid(new String[][]{
                {"Ctrl+C", "CTRL_C"}, {"Ctrl+V", "CTRL_V"}, {"Ctrl+Z", "CTRL_Z"},
                {"Ctrl+A", "CTRL_A"}, {"Ctrl+S", "CTRL_S"}, {"Alt+Tab", "ALT_TAB"},
                {"Win+D", "WIN_D"}, {"Win+E", "WIN_E"}, {"TaskMgr", "TASKMGR"}
        }, 3));

        col.addView(sectionLabel("NUMPAD"));
        col.addView(keyGrid(new String[][]{
                {"7", "NUM_7"}, {"8", "NUM_8"}, {"9", "NUM_9"}, {"/", "NUM_DIV"},
                {"4", "NUM_4"}, {"5", "NUM_5"}, {"6", "NUM_6"}, {"*", "NUM_MUL"},
                {"1", "NUM_1"}, {"2", "NUM_2"}, {"3", "NUM_3"}, {"-", "NUM_MINUS"},
                {"0", "NUM_0"}, {".", "NUM_DOT"}, {"+", "NUM_PLUS"}, {"⏎", "NUM_ENTER"}
        }, 4));

        col.addView(sectionLabel("FUNCTION KEYS"));
        col.addView(keyGrid(new String[][]{
                {"F1", "F1"}, {"F2", "F2"}, {"F3", "F3"}, {"F4", "F4"},
                {"F5", "F5"}, {"F6", "F6"}, {"F7", "F7"}, {"F8", "F8"},
                {"F9", "F9"}, {"F10", "F10"}, {"F11", "F11"}, {"F12", "F12"}
        }, 4));

        sv.addView(col);
        return sv;
    }

    // ---- 3. MEDIA & PRESENTATION REMOTE TAB ----
    private View buildMediaPptTab() {
        ScrollView sv = new ScrollView(this);
        LinearLayout col = new LinearLayout(this);
        col.setOrientation(LinearLayout.VERTICAL);
        col.setPadding(dp(12), dp(6), dp(12), dp(24));

        col.addView(sectionLabel("PC VOLUME"));
        col.addView(keyGrid(new String[][]{
                {"Vol −", "VOL_DN"}, {"Mute", "MUTE"}, {"Vol +", "VOL_UP"}
        }, 3));

        col.addView(sectionLabel("MEDIA PLAYBACK"));
        col.addView(keyGrid(new String[][]{
                {"⏮ Prev", "PREV"}, {"⏯ Play", "PLAY"}, {"⏭ Next", "NEXT"}, {"⏹ Stop", "STOP"}
        }, 2));

        col.addView(sectionLabel("PRESENTATION (POWERPOINT / SLIDES)"));
        col.addView(keyGrid(new String[][]{
                {"Start (F5)", "PPT_START"}, {"Current (Shift+F5)", "PPT_CUR"},
                {"◀ Prev Slide", "PPT_PREV"}, {"Next Slide ▶", "PPT_NEXT"},
                {"Black Screen (B)", "PPT_BLACK"}, {"End Show (Esc)", "PPT_ESC"}
        }, 2));

        sv.addView(col);
        return sv;
    }

    // ---- 4. PC FILE EXPLORER TAB ----
    private View buildFilesTab() {
        LinearLayout col = new LinearLayout(this);
        col.setOrientation(LinearLayout.VERTICAL);
        col.setPadding(dp(12), dp(6), dp(12), dp(12));

        LinearLayout nav = new LinearLayout(this);
        nav.setOrientation(LinearLayout.HORIZONTAL);
        nav.setGravity(Gravity.CENTER_VERTICAL);
        Button upBtn = smallBtn("↑ Up", BG_CARD, true);
        upBtn.setOnClickListener(v -> {
            if (!parentPcPath.isEmpty()) loadPcDirectory(parentPcPath);
            else loadPcDirectory("drives");
        });
        Button drivesBtn = smallBtn("Drives", BG_CARD, true);
        drivesBtn.setOnClickListener(v -> loadPcDirectory("drives"));
        nav.addView(upBtn, new LinearLayout.LayoutParams(dp(64), dp(36)));
        LinearLayout.LayoutParams dlp = new LinearLayout.LayoutParams(dp(70), dp(36));
        dlp.leftMargin = dp(6);
        nav.addView(drivesBtn, dlp);
        filesPathLabel = text("drives", 11, TEXT_MUTED, false);
        filesPathLabel.setPadding(dp(8), 0, 0, 0);
        filesPathLabel.setSingleLine(true);
        nav.addView(filesPathLabel, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        col.addView(nav);

        ScrollView sv = new ScrollView(this);
        filesListContainer = new LinearLayout(this);
        filesListContainer.setOrientation(LinearLayout.VERTICAL);
        filesListContainer.setPadding(0, dp(8), 0, dp(16));
        sv.addView(filesListContainer);
        col.addView(sv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));
        return col;
    }

    private void loadPcDirectory(final String path) {
        filesPathLabel.setText(path);
        httpExec.execute(() -> {
            try {
                String enc = URLEncoder.encode(path, "UTF-8");
                String body = httpGetString(Prefs.activeBaseUrl(this) + "/api/pc/files?path=" + enc);
                JSONObject json = new JSONObject(body);
                if (!json.optBoolean("ok", false)) {
                    String err = json.optString("error", "Unavailable");
                    mainHandler.post(() -> {
                        filesListContainer.removeAllViews();
                        filesListContainer.addView(text(err, 12.5f, TEXT_MUTED, false));
                    });
                    return;
                }
                currentPcPath = json.optString("path", "drives");
                parentPcPath = json.optString("parent", "");
                JSONArray entries = json.optJSONArray("entries");
                mainHandler.post(() -> {
                    filesPathLabel.setText(currentPcPath);
                    filesListContainer.removeAllViews();
                    if (entries == null || entries.length() == 0) {
                        filesListContainer.addView(text("(Empty folder)", 12.5f, TEXT_MUTED, false));
                        return;
                    }
                    for (int i = 0; i < entries.length(); i++) {
                        JSONObject e = entries.optJSONObject(i);
                        if (e == null) continue;
                        final String name = e.optString("name");
                        final String fullPath = e.optString("path");
                        final boolean isDir = e.optBoolean("isDir", false);
                        final long size = e.optLong("size", 0);
                        Button row = smallBtn((isDir ? "📁 " : "📄 ") + name + (isDir ? "" : "  (" + fmtBytes(size) + ")"), BG_CARD, true);
                        row.setGravity(Gravity.START | Gravity.CENTER_VERTICAL);
                        row.setPadding(dp(12), dp(10), dp(12), dp(10));
                        row.setOnClickListener(v -> {
                            if (isDir) loadPcDirectory(fullPath);
                            else downloadPcFile(fullPath, name);
                        });
                        filesListContainer.addView(row, matchLp(0, dp(6)));
                    }
                });
            } catch (Exception ex) {
                mainHandler.post(() -> {
                    filesListContainer.removeAllViews();
                    filesListContainer.addView(text("Error: " + ex.getMessage(), 12f, TEXT_MUTED, false));
                });
            }
        });
    }

    private void downloadPcFile(final String fullPath, final String name) {
        Toast.makeText(this, "Downloading " + name + "…", Toast.LENGTH_SHORT).show();
        httpExec.execute(() -> {
            HttpURLConnection conn = null;
            try {
                String enc = URLEncoder.encode(fullPath, "UTF-8");
                URL url = new URL(Prefs.activeBaseUrl(this) + "/api/pc/file?path=" + enc);
                conn = (HttpURLConnection) url.openConnection();
                conn.setRequestProperty("X-LocalLink-Token", token);
                conn.setConnectTimeout(6000);
                conn.setReadTimeout(30000);
                if (conn.getResponseCode() != 200) throw new Exception("HTTP " + conn.getResponseCode());

                File outDir = new File(getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS), "LocalLink");
                if (!outDir.exists()) outDir.mkdirs();
                File outFile = new File(outDir, name.replaceAll("[\\\\/:*?\"<>|]", "_"));
                try (InputStream in = new BufferedInputStream(conn.getInputStream());
                     OutputStream out = new FileOutputStream(outFile)) {
                    byte[] buf = new byte[32 * 1024];
                    int n;
                    while ((n = in.read(buf)) > 0) out.write(buf, 0, n);
                }
                mainHandler.post(() -> Toast.makeText(this, "Saved: " + outFile.getAbsolutePath(), Toast.LENGTH_LONG).show());
            } catch (Exception ex) {
                mainHandler.post(() -> Toast.makeText(this, "Download failed: " + ex.getMessage(), Toast.LENGTH_LONG).show());
            } finally {
                if (conn != null) conn.disconnect();
            }
        });
    }

    // ---- 5. PC TASK MANAGER TAB ----
    private View buildTasksTab() {
        LinearLayout col = new LinearLayout(this);
        col.setOrientation(LinearLayout.VERTICAL);
        col.setPadding(dp(12), dp(6), dp(12), dp(12));

        Button refBtn = smallBtn("Refresh Running Processes", ACCENT, false);
        refBtn.setOnClickListener(v -> loadPcTasks());
        col.addView(refBtn, matchLp(0, dp(8)));

        ScrollView sv = new ScrollView(this);
        tasksListContainer = new LinearLayout(this);
        tasksListContainer.setOrientation(LinearLayout.VERTICAL);
        sv.addView(tasksListContainer);
        col.addView(sv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));
        return col;
    }

    private void loadPcTasks() {
        httpExec.execute(() -> {
            try {
                String body = httpGetString(Prefs.activeBaseUrl(this) + "/api/pc/tasks");
                JSONObject json = new JSONObject(body);
                if (!json.optBoolean("ok", false)) {
                    String err = json.optString("error", "Unavailable");
                    mainHandler.post(() -> {
                        tasksListContainer.removeAllViews();
                        tasksListContainer.addView(text(err, 12.5f, TEXT_MUTED, false));
                    });
                    return;
                }
                JSONArray arr = json.optJSONArray("tasks");
                mainHandler.post(() -> {
                    tasksListContainer.removeAllViews();
                    if (arr == null) return;
                    for (int i = 0; i < arr.length(); i++) {
                        JSONObject t = arr.optJSONObject(i);
                        if (t == null) continue;
                        final int pid = t.optInt("pid");
                        final String name = t.optString("name");
                        final String title = t.optString("title", "");
                        final double mb = t.optDouble("memoryMb", 0);
                        final boolean prot = t.optBoolean("protected", false);

                        LinearLayout row = new LinearLayout(this);
                        row.setOrientation(LinearLayout.HORIZONTAL);
                        row.setGravity(Gravity.CENTER_VERTICAL);
                        row.setPadding(dp(10), dp(8), dp(8), dp(8));
                        row.setBackground(round(BG_CARD, BORDER, 8));

                        LinearLayout info = new LinearLayout(this);
                        info.setOrientation(LinearLayout.VERTICAL);
                        info.addView(text(name + "  •  " + String.format(Locale.US, "%.0f MB", mb), 12.5f, TEXT_PRI, true));
                        if (!title.isEmpty()) info.addView(text(title, 10.5f, TEXT_MUTED, false));
                        row.addView(info, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));

                        if (!prot) {
                            Button endBtn = smallBtn("End", DANGER, false);
                            endBtn.setOnClickListener(v -> confirmKillTask(pid, name));
                            row.addView(endBtn, new LinearLayout.LayoutParams(dp(56), dp(34)));
                        }
                        tasksListContainer.addView(row, matchLp(0, dp(6)));
                    }
                });
            } catch (Exception ex) {
                mainHandler.post(() -> {
                    tasksListContainer.removeAllViews();
                    tasksListContainer.addView(text("Error: " + ex.getMessage(), 12f, TEXT_MUTED, false));
                });
            }
        });
    }

    private void confirmKillTask(final int pid, final String name) {
        new AlertDialog.Builder(this)
                .setTitle("Close " + name + "?")
                .setMessage("PID " + pid + " will be terminated on your PC.")
                .setPositiveButton("End Task", (d, w) -> httpExec.execute(() -> {
                    try {
                        String resp = httpPostJson(Prefs.activeBaseUrl(this) + "/api/pc/task/kill", "{\"pid\":" + pid + "}");
                        JSONObject j = new JSONObject(resp);
                        mainHandler.post(() -> {
                            Toast.makeText(this, j.optString("message", "Done"), Toast.LENGTH_SHORT).show();
                            loadPcTasks();
                        });
                    } catch (Exception ex) {
                        mainHandler.post(() -> Toast.makeText(this, ex.getMessage(), Toast.LENGTH_SHORT).show());
                    }
                }))
                .setNegativeButton("Cancel", null)
                .show();
    }

    // ---- 6. ON-DEMAND PC SCREEN PREVIEW TAB ----
    private View buildScreenTab() {
        LinearLayout col = new LinearLayout(this);
        col.setOrientation(LinearLayout.VERTICAL);
        col.setPadding(dp(12), dp(6), dp(12), dp(12));

        LinearLayout ctrl = new LinearLayout(this);
        ctrl.setOrientation(LinearLayout.HORIZONTAL);
        Button startBtn = smallBtn("Start Preview", ACCENT, false);
        startBtn.setOnClickListener(v -> {
            screenPolling = true;
            mainHandler.removeCallbacks(screenTick);
            mainHandler.post(screenTick);
        });
        Button stopBtn = smallBtn("Stop", BG_CARD, true);
        stopBtn.setOnClickListener(v -> {
            screenPolling = false;
            mainHandler.removeCallbacks(screenTick);
            screenStatus.setText("Paused");
        });
        ctrl.addView(startBtn, new LinearLayout.LayoutParams(0, dp(38), 1f));
        LinearLayout.LayoutParams slp = new LinearLayout.LayoutParams(dp(74), dp(38));
        slp.leftMargin = dp(6);
        ctrl.addView(stopBtn, slp);
        col.addView(ctrl);

        screenStatus = text("Enable 'PC Screen Preview' on your laptop's Remote Control page, then tap Start.", 11, TEXT_MUTED, false);
        screenStatus.setPadding(0, dp(6), 0, dp(6));
        col.addView(screenStatus);

        screenView = new ImageView(this);
        screenView.setScaleType(ImageView.ScaleType.FIT_CENTER);
        screenView.setBackground(round(Color.BLACK, BORDER, 12));
        screenView.setOnTouchListener((v, e) -> {
            if (e.getAction() == MotionEvent.ACTION_UP && screenView.getDrawable() != null) {
                int dw = screenView.getDrawable().getIntrinsicWidth();
                int dh = screenView.getDrawable().getIntrinsicHeight();
                if (dw > 0 && dh > 0) {
                    android.graphics.Matrix inv = new android.graphics.Matrix();
                    if (screenView.getImageMatrix().invert(inv)) {
                        float[] pts = new float[]{e.getX(), e.getY()};
                        inv.mapPoints(pts);
                        float nx = Math.max(0f, Math.min(1f, pts[0] / dw));
                        float ny = Math.max(0f, Math.min(1f, pts[1] / dh));
                        sendUdp(String.format(Locale.US, "A %.4f %.4f", nx, ny));
                        sendUdp("C L");
                    }
                }
            }
            return true;
        });
        col.addView(screenView, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));
        return col;
    }

    private void fetchScreenFrame() {
        if (!screenInFlight.compareAndSet(false, true)) return;
        httpExec.execute(() -> {
            HttpURLConnection conn = null;
            try {
                URL url = new URL(Prefs.activeBaseUrl(this) + "/api/pc/screen?w=960");
                conn = (HttpURLConnection) url.openConnection();
                conn.setRequestProperty("X-LocalLink-Token", token);
                conn.setConnectTimeout(3000);
                conn.setReadTimeout(3000);
                int code = conn.getResponseCode();
                if (code != 200) {
                    mainHandler.post(() -> screenStatus.setText(code == 403
                            ? "Disabled on laptop — enable in Remote Control settings."
                            : "Waiting (" + code + ")…"));
                    return;
                }
                ByteArrayOutputStream baos = new ByteArrayOutputStream(32 * 1024);
                try (InputStream in = conn.getInputStream()) {
                    byte[] buf = new byte[16 * 1024];
                    int n;
                    while ((n = in.read(buf)) > 0) baos.write(buf, 0, n);
                }
                byte[] jpg = baos.toByteArray();
                Bitmap bmp = BitmapFactory.decodeByteArray(jpg, 0, jpg.length);
                if (bmp != null) {
                    mainHandler.post(() -> {
                        screenView.setImageBitmap(bmp);
                        screenStatus.setText("Live • Tap image to click (" + (jpg.length / 1024) + " KB/frame)");
                    });
                }
            } catch (Exception ex) {
                mainHandler.post(() -> screenStatus.setText("Offline: " + ex.getMessage()));
            } finally {
                if (conn != null) conn.disconnect();
                screenInFlight.set(false);
            }
        });
    }

    // ---- 7. GUARDED PC POWER CONTROLS TAB ----
    private View buildPowerTab() {
        ScrollView sv = new ScrollView(this);
        LinearLayout col = new LinearLayout(this);
        col.setOrientation(LinearLayout.VERTICAL);
        col.setPadding(dp(12), dp(6), dp(12), dp(24));

        col.addView(text("Requires 'Allow Power Actions' to be enabled in LocalLink on your laptop.", 12, TEXT_MUTED, false));
        col.addView(powerBtn("Lock PC", "lock", BG_CARD, false));
        col.addView(powerBtn("Sleep PC", "sleep", BG_CARD, true));
        col.addView(powerBtn("Restart PC (5s delay)", "restart", DANGER, true));
        col.addView(powerBtn("Shutdown PC (5s delay)", "shutdown", DANGER, true));
        col.addView(powerBtn("Cancel Pending Shutdown / Restart", "cancel", GREEN, false));
        sv.addView(col);
        return sv;
    }

    private Button powerBtn(final String label, final String action, int color, final boolean confirm) {
        Button b = smallBtn(label, color, color == BG_CARD);
        b.setOnClickListener(v -> {
            if (!confirm) {
                sendPower(action);
                return;
            }
            new AlertDialog.Builder(this)
                    .setTitle(label + "?")
                    .setMessage("Are you sure you want to send '" + action + "' to your laptop?")
                    .setPositiveButton("Confirm", (d, w) -> sendPower(action))
                    .setNegativeButton("Cancel", null)
                    .show();
        });
        LinearLayout.LayoutParams lp = matchLp(dp(10), 0);
        lp.height = dp(48);
        b.setLayoutParams(lp);
        return b;
    }

    private void sendPower(final String action) {
        httpExec.execute(() -> {
            try {
                String resp = httpPostJson(Prefs.activeBaseUrl(this) + "/api/pc/power", "{\"action\":\"" + action + "\"}");
                JSONObject j = new JSONObject(resp);
                mainHandler.post(() -> Toast.makeText(this, j.optString("message", "Sent"), Toast.LENGTH_LONG).show());
            } catch (Exception ex) {
                mainHandler.post(() -> Toast.makeText(this, "Power error: " + ex.getMessage(), Toast.LENGTH_LONG).show());
            }
        });
    }

    // ---- HTTP helpers ----
    private String httpGetString(String urlStr) throws Exception {
        HttpURLConnection conn = (HttpURLConnection) new URL(urlStr).openConnection();
        conn.setRequestProperty("X-LocalLink-Token", token);
        conn.setConnectTimeout(5000);
        conn.setReadTimeout(8000);
        try (InputStream in = conn.getResponseCode() >= 400 ? conn.getErrorStream() : conn.getInputStream()) {
            ByteArrayOutputStream baos = new ByteArrayOutputStream();
            if (in != null) {
                byte[] buf = new byte[4096];
                int n;
                while ((n = in.read(buf)) > 0) baos.write(buf, 0, n);
            }
            return baos.toString("UTF-8");
        } finally {
            conn.disconnect();
        }
    }

    private String httpPostJson(String urlStr, String jsonBody) throws Exception {
        HttpURLConnection conn = (HttpURLConnection) new URL(urlStr).openConnection();
        conn.setRequestMethod("POST");
        conn.setDoOutput(true);
        conn.setRequestProperty("X-LocalLink-Token", token);
        conn.setRequestProperty("Content-Type", "application/json; charset=utf-8");
        conn.setConnectTimeout(5000);
        conn.setReadTimeout(8000);
        try (OutputStream out = conn.getOutputStream()) {
            out.write(jsonBody.getBytes(StandardCharsets.UTF_8));
        }
        try (InputStream in = conn.getResponseCode() >= 400 ? conn.getErrorStream() : conn.getInputStream()) {
            ByteArrayOutputStream baos = new ByteArrayOutputStream();
            if (in != null) {
                byte[] buf = new byte[4096];
                int n;
                while ((n = in.read(buf)) > 0) baos.write(buf, 0, n);
            }
            return baos.toString("UTF-8");
        } finally {
            conn.disconnect();
        }
    }

    // ---- UI helpers ----
    private LinearLayout keyGrid(String[][] items, int cols) {
        LinearLayout wrap = new LinearLayout(this);
        wrap.setOrientation(LinearLayout.VERTICAL);
        LinearLayout row = null;
        for (int i = 0; i < items.length; i++) {
            if (i % cols == 0) {
                row = new LinearLayout(this);
                row.setOrientation(LinearLayout.HORIZONTAL);
                wrap.addView(row, matchLp(0, dp(6)));
            }
            final String cmd = items[i][1];
            Button b = smallBtn(items[i][0], BG_CARD, true);
            b.setOnClickListener(v -> sendUdp("K " + cmd));
            LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(0, dp(42), 1f);
            if ((i % cols) < cols - 1) lp.rightMargin = dp(6);
            row.addView(b, lp);
        }
        // Fill incomplete row so widths remain uniform
        int rem = items.length % cols;
        if (rem != 0 && row != null) {
            for (int j = rem; j < cols; j++) {
                row.addView(new View(this), new LinearLayout.LayoutParams(0, 1, 1f));
            }
        }
        return wrap;
    }

    private TextView sectionLabel(String s) {
        TextView tv = text(s, 11, TEXT_MUTED, true);
        tv.setPadding(dp(2), dp(12), 0, dp(6));
        return tv;
    }

    private Button smallBtn(String label, int bg, boolean border) {
        Button b = new Button(this);
        b.setText(label);
        b.setAllCaps(false);
        b.setTextColor(TEXT_PRI);
        b.setTextSize(12f);
        b.setBackground(round(bg, border ? BORDER : bg, 9));
        b.setPadding(dp(8), dp(6), dp(8), dp(6));
        return b;
    }

    private TextView text(String s, float sp, int color, boolean bold) {
        TextView tv = new TextView(this);
        tv.setText(s);
        tv.setTextSize(sp);
        tv.setTextColor(color);
        if (bold) tv.setTypeface(null, Typeface.BOLD);
        return tv;
    }

    private GradientDrawable round(int fill, int stroke, int radiusDp) {
        GradientDrawable gd = new GradientDrawable();
        gd.setColor(fill);
        gd.setStroke(dp(1), stroke);
        gd.setCornerRadius(dp(radiusDp));
        return gd;
    }

    private LinearLayout.LayoutParams matchLp(int top, int bottom) {
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        lp.topMargin = top;
        lp.bottomMargin = bottom;
        return lp;
    }

    private String fmtBytes(long b) {
        if (b < 1024) return b + " B";
        if (b < 1024 * 1024) return String.format(Locale.US, "%.1f KB", b / 1024.0);
        if (b < 1024L * 1024 * 1024) return String.format(Locale.US, "%.1f MB", b / (1024.0 * 1024));
        return String.format(Locale.US, "%.2f GB", b / (1024.0 * 1024 * 1024));
    }

    private int dp(int v) {
        return Math.round(v * getResources().getDisplayMetrics().density);
    }

    @Override
    protected void onPause() {
        screenPolling = false;
        mainHandler.removeCallbacks(screenTick);
        if (isDragging) {
            sendUdp("U L");
            isDragging = false;
        }
        super.onPause();
    }

    @Override
    protected void onDestroy() {
        screenPolling = false;
        mainHandler.removeCallbacksAndMessages(null);
        udpExec.shutdownNow();
        httpExec.shutdownNow();
        if (udpSocket != null) {
            try { udpSocket.close(); } catch (Exception ignored) {}
        }
        super.onDestroy();
    }
}
