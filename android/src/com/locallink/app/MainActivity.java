package com.locallink.app;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.ClipData;
import android.content.ComponentName;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.provider.Settings;
import android.text.InputType;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.Button;
import android.widget.CheckBox;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;

public class MainActivity extends Activity implements LinkService.StatusListener {
    private static final int REQ_PICK_FILES = 1001;
    private static final int REQ_PERMS = 1002;

    private TextView statusBadge;
    private TextView connModeBar;
    private TextView ztStatusView;
    private EditText hostInput, portInput, tokenInput, ztNetInput, ztPcIpInput;
    private TextView logView;
    private CheckBox notifCheck, callCheck;

    private static final int BG_DARK = Color.parseColor("#0D1117");
    private static final int BG_CARD = Color.parseColor("#161F2E");
    private static final int BG_INPUT = Color.parseColor("#0B0F15");
    private static final int BORDER = Color.parseColor("#263348");
    private static final int ACCENT = Color.parseColor("#3B82F6");
    private static final int GREEN = Color.parseColor("#10B981");
    private static final int TEXT_PRI = Color.parseColor("#F1F5F9");
    private static final int TEXT_MUTED = Color.parseColor("#94A3B8");

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        buildUi();
        requestInitialPermissions();
        handleInviteIntent(getIntent());
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        handleInviteIntent(intent);
    }

    private void handleInviteIntent(Intent intent) {
        if (intent == null) return;
        String h = intent.getStringExtra("invite_host");
        String t = intent.getStringExtra("invite_token");
        if (h != null && t != null && !t.isEmpty()) {
            int p = intent.getIntExtra("invite_port", 48765);
            String pc = intent.getStringExtra("invite_pc");
            showInviteDialog(h, p, t, pc != null ? pc : "PC");
            intent.removeExtra("invite_host");
            intent.removeExtra("invite_token");
        }
    }

    private void showInviteDialog(String host, int port, String token, String pcName) {
        runOnUiThread(() -> {
            if (isFinishing()) return;
            new AlertDialog.Builder(this)
                    .setTitle("Pair with " + pcName + "?")
                    .setMessage("Address: " + host + ":" + port + "\nCode: " + token + "\n\nOnly tap Pair if you clicked 'Pair App' on your own laptop.")
                    .setPositiveButton("Pair", (d, w) -> {
                        Prefs.saveConnection(this, pcName, host, port, token);
                        hostInput.setText(host);
                        portInput.setText(String.valueOf(port));
                        tokenInput.setText(token);
                        LinkService.startServiceCompat(this, LinkService.ACTION_START);
                        appendLog("Accepted pairing from " + pcName + " (" + host + ":" + port + ")");
                    })
                    .setNegativeButton("Cancel", null)
                    .show();
        });
    }

    @Override
    protected void onResume() {
        super.onResume();
        LinkService.addListener(this);
        DiscoveryResponder.ensureRunning(this);
        DiscoveryResponder.setInviteListener(this::showInviteDialog);
        hostInput.setText(Prefs.getHost(this));
        portInput.setText(String.valueOf(Prefs.getPort(this)));
        tokenInput.setText(Prefs.getToken(this));
        if (ztNetInput != null) ztNetInput.setText(Prefs.getZeroTierNetworkId(this));
        if (ztPcIpInput != null) ztPcIpInput.setText(Prefs.getZeroTierPcIp(this));
        refreshZeroTierCard();
        updateStatusBadge(LinkService.isConnected(),
                LinkService.isConnected() ? "Connected • " + Prefs.activeHost(this) : (LinkService.isRunning() ? "Connecting…" : "Disconnected"));
    }

    @Override
    protected void onPause() {
        LinkService.removeListener(this);
        DiscoveryResponder.setInviteListener(null);
        super.onPause();
    }

    private void buildUi() {
        ScrollView scroll = new ScrollView(this);
        scroll.setBackgroundColor(BG_DARK);
        scroll.setFillViewport(true);

        // Center content cleanly with max width on tablets/foldables while filling small & normal phones
        android.widget.FrameLayout outer = new android.widget.FrameLayout(this);
        outer.setBackgroundColor(BG_DARK);

        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        int basePadH = dp(16);
        int basePadTop = dp(16);
        int basePadBot = dp(24);
        root.setPadding(basePadH, basePadTop, basePadH, basePadBot);

        // Respect Android 15/16 edge-to-edge system bars, punch-holes, notches, and landscape nav bars
        scroll.setOnApplyWindowInsetsListener((v, insets) -> {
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
            root.setPadding(basePadH + l, basePadTop + t, basePadH + r, basePadBot + b);
            return insets;
        });

        int screenW = getResources().getDisplayMetrics().widthPixels;
        int maxContentW = Math.min(screenW, dp(640));
        android.widget.FrameLayout.LayoutParams rootLp = new android.widget.FrameLayout.LayoutParams(
                screenW > dp(680) ? maxContentW : ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT,
                Gravity.CENTER_HORIZONTAL);
        outer.addView(root, rootLp);
        scroll.addView(outer);

        // Header
        TextView title = makeText("LocalLink", 26, TEXT_PRI, true);
        root.addView(title);
        connModeBar = makeText("○ Not connected (USB / Wi-Fi / VPN)", 11.5f, TEXT_MUTED, true);
        connModeBar.setPadding(dp(10), dp(5), dp(10), dp(5));
        connModeBar.setBackground(roundRect(BG_CARD, BORDER, 8));
        LinearLayout.LayoutParams cmLp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        cmLp.topMargin = dp(4);
        cmLp.bottomMargin = dp(10);
        root.addView(connModeBar, cmLp);

        // Status badge
        statusBadge = makeText("Disconnected", 13, TEXT_PRI, true);
        statusBadge.setPadding(dp(14), dp(10), dp(14), dp(10));
        statusBadge.setBackground(roundRect(BG_CARD, BORDER, 10));
        root.addView(statusBadge, lpMatch(0, dp(14)));

        // Pairing Card
        LinearLayout pairCard = card();
        pairCard.addView(makeText("PAIR WITH LAPTOP", 11, ACCENT, true));
        hostInput = makeInput("PC IP (LAN / VPN IP, or 127.0.0.1 for USB)", Prefs.getHost(this));
        pairCard.addView(hostInput, lpMatch(dp(8), dp(8)));

        LinearLayout row = new LinearLayout(this);
        row.setOrientation(LinearLayout.HORIZONTAL);
        portInput = makeInput("Port", String.valueOf(Prefs.getPort(this)));
        portInput.setInputType(InputType.TYPE_CLASS_NUMBER);
        tokenInput = makeInput("Pairing Code", Prefs.getToken(this));
        row.addView(portInput, new LinearLayout.LayoutParams(dp(84), ViewGroup.LayoutParams.WRAP_CONTENT));
        View spacer = new View(this);
        row.addView(spacer, new LinearLayout.LayoutParams(dp(8), 1));
        row.addView(tokenInput, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        pairCard.addView(row, lpMatch(0, dp(10)));

        LinearLayout btnRow = new LinearLayout(this);
        btnRow.setOrientation(LinearLayout.HORIZONTAL);
        Button discoverBtn = makeButton("Auto-Discover", BG_INPUT, true);
        discoverBtn.setOnClickListener(v -> discoverPc());
        Button connectBtn = makeButton("Connect", ACCENT, false);
        connectBtn.setOnClickListener(v -> saveAndConnect());
        btnRow.addView(discoverBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        btnRow.addView(new View(this), new LinearLayout.LayoutParams(dp(8), 1));
        btnRow.addView(connectBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        pairCard.addView(btnRow, lpMatch(0, dp(8)));

        Button savedBtn = makeButton("Saved Laptops / PCs", BG_INPUT, true);
        savedBtn.setOnClickListener(v -> showSavedPcsDialog());
        pairCard.addView(savedBtn, lpMatch(0, dp(8)));

        Button discBtn = makeButton("Disconnect Service", BG_INPUT, true);
        discBtn.setOnClickListener(v -> LinkService.startServiceCompat(this, LinkService.ACTION_STOP));
        pairCard.addView(discBtn, lpMatch(0, 0));
        root.addView(pairCard, lpMatch(0, dp(14)));

        // Internet Access (ZeroTier Encrypted Mesh) Card
        LinearLayout ztCard = card();
        ztCard.addView(makeText("INTERNET ACCESS — ZEROTIER", 11, GREEN, true));
        ztStatusView = makeText("Checking ZeroTier One…", 11.5f, TEXT_MUTED, false);
        ztStatusView.setPadding(0, dp(4), 0, dp(6));
        ztCard.addView(ztStatusView);

        ztNetInput = makeInput("ZeroTier Network ID (16 hex)", Prefs.getZeroTierNetworkId(this));
        ztCard.addView(ztNetInput, lpMatch(0, dp(8)));

        ztPcIpInput = makeInput("Laptop ZeroTier IP (e.g. 10.147.x.x)", Prefs.getZeroTierPcIp(this));
        ztCard.addView(ztPcIpInput, lpMatch(0, dp(8)));

        LinearLayout ztRow = new LinearLayout(this);
        ztRow.setOrientation(LinearLayout.HORIZONTAL);
        Button ztOpenBtn = makeButton("Open ZeroTier One", BG_INPUT, true);
        ztOpenBtn.setAllCaps(false);
        ztOpenBtn.setTextSize(12f);
        ztOpenBtn.setOnClickListener(v -> {
            String netId = ztNetInput.getText().toString().trim().toLowerCase();
            if (!netId.isEmpty()) {
                Prefs.setZeroTierNetworkId(this, netId);
                android.content.ClipboardManager cm = (android.content.ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
                if (cm != null) cm.setPrimaryClip(ClipData.newPlainText("ZeroTier Network ID", netId));
                Toast.makeText(this, "Copied Network ID — paste inside ZeroTier One", Toast.LENGTH_SHORT).show();
            }
            ZeroTierHelper.openOrInstall(this);
        });
        Button ztConnBtn = makeButton("Connect via ZT", ACCENT, false);
        ztConnBtn.setAllCaps(false);
        ztConnBtn.setTextSize(12f);
        ztConnBtn.setOnClickListener(v -> {
            String ztIp = ztPcIpInput.getText().toString().trim();
            String netId = ztNetInput.getText().toString().trim().toLowerCase();
            if (!netId.isEmpty()) Prefs.setZeroTierNetworkId(this, netId);
            if (ztIp.isEmpty()) {
                Toast.makeText(this, "Enter your laptop's ZeroTier IP first", Toast.LENGTH_SHORT).show();
                return;
            }
            Prefs.setZeroTierPcIp(this, ztIp);
            String tok = tokenInput.getText().toString().trim().toUpperCase();
            int prt = 48765;
            try { prt = Integer.parseInt(portInput.getText().toString().trim()); } catch (Exception ignored) {}
            if (tok.isEmpty()) {
                Toast.makeText(this, "Enter your laptop's Pairing Code first", Toast.LENGTH_SHORT).show();
                return;
            }
            Prefs.saveConnection(this, ztIp, prt, tok);
            hostInput.setText(ztIp);
            LinkService.startServiceCompat(this, LinkService.ACTION_STOP);
            LinkService.startServiceCompat(this, LinkService.ACTION_START);
            appendLog("Connecting via ZeroTier → " + ztIp + ":" + prt);
        });
        ztRow.addView(ztOpenBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        ztRow.addView(new View(this), new LinearLayout.LayoutParams(dp(8), 1));
        ztRow.addView(ztConnBtn, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        ztCard.addView(ztRow, lpMatch(0, 0));
        root.addView(ztCard, lpMatch(0, dp(14)));

        // Quick Actions Card
        LinearLayout actCard = card();
        actCard.addView(makeText("QUICK ACTIONS", 11, GREEN, true));

        Button remoteBtn = makeButton("PC Remote Control (Mouse & Keyboard)", ACCENT, false);
        remoteBtn.setOnClickListener(v -> {
            savePrefsOnly();
            if (!Prefs.isConfigured(this)) {
                Toast.makeText(this, "Pair with your laptop first!", Toast.LENGTH_SHORT).show();
                return;
            }
            startActivity(new Intent(this, RemoteControlActivity.class));
        });
        actCard.addView(remoteBtn, lpMatch(dp(10), dp(8)));

        Button sendFileBtn = makeButton("Send Photo / File(s) to Laptop", BG_INPUT, true);
        sendFileBtn.setOnClickListener(v -> pickFiles());
        actCard.addView(sendFileBtn, lpMatch(0, dp(8)));

        Button sendClipBtn = makeButton("Send Phone Clipboard to Laptop", BG_INPUT, true);
        sendClipBtn.setOnClickListener(v -> {
            savePrefsOnly();
            LinkService.sendCurrentClipboard(this);
            Toast.makeText(this, "Sent clipboard", Toast.LENGTH_SHORT).show();
        });
        actCard.addView(sendClipBtn, lpMatch(0, dp(8)));

        TextView camLbl = makeText("SHARE THIS PHONE'S CAMERA → PC", 10.5f, TEXT_MUTED, true);
        camLbl.setPadding(dp(2), dp(4), 0, dp(6));
        actCard.addView(camLbl);

        LinearLayout camRow = new LinearLayout(this);
        camRow.setOrientation(LinearLayout.HORIZONTAL);
        Button camBack = makeButton("Share Rear", BG_INPUT, true);
        camBack.setAllCaps(false);
        camBack.setTextSize(12f);
        camBack.setPadding(dp(4), dp(8), dp(4), dp(8));
        camBack.setOnClickListener(v -> startCam("back"));
        Button camFront = makeButton("Share Front", BG_INPUT, true);
        camFront.setAllCaps(false);
        camFront.setTextSize(12f);
        camFront.setPadding(dp(4), dp(8), dp(4), dp(8));
        camFront.setOnClickListener(v -> startCam("front"));
        Button camStop = makeButton("Stop", BG_INPUT, true);
        camStop.setAllCaps(false);
        camStop.setTextSize(12f);
        camStop.setPadding(dp(4), dp(8), dp(4), dp(8));
        camStop.setOnClickListener(v -> LinkService.startServiceCompat(this, LinkService.ACTION_CAM_STOP));
        camRow.addView(camBack, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        camRow.addView(new View(this), new LinearLayout.LayoutParams(dp(6), 1));
        camRow.addView(camFront, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        camRow.addView(new View(this), new LinearLayout.LayoutParams(dp(6), 1));
        camRow.addView(camStop, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        actCard.addView(camRow, lpMatch(0, 0));
        root.addView(actCard, lpMatch(0, dp(14)));

        // Permissions & Toggles Card
        LinearLayout permCard = card();
        permCard.addView(makeText("FEATURES & PERMISSIONS", 11, TEXT_MUTED, true));

        notifCheck = new CheckBox(this);
        notifCheck.setText("Mirror notifications to laptop");
        notifCheck.setTextColor(TEXT_PRI);
        notifCheck.setChecked(Prefs.isMirrorNotifs(this));
        notifCheck.setOnCheckedChangeListener((b, ch) -> Prefs.setMirrorNotifs(this, ch));
        permCard.addView(notifCheck, lpMatch(dp(6), dp(2)));

        callCheck = new CheckBox(this);
        callCheck.setText("Send incoming call alerts to laptop");
        callCheck.setTextColor(TEXT_PRI);
        callCheck.setChecked(Prefs.isMirrorCalls(this));
        callCheck.setOnCheckedChangeListener((b, ch) -> Prefs.setMirrorCalls(this, ch));
        permCard.addView(callCheck, lpMatch(0, dp(8)));

        Button notifPermBtn = makeButton("Grant Notification Access (Settings)", BG_INPUT, true);
        notifPermBtn.setOnClickListener(v -> startActivity(new Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS)));
        permCard.addView(notifPermBtn, lpMatch(0, dp(8)));

        Button runtimePermBtn = makeButton("Grant Camera / Call / Notif / SMS Perms", BG_INPUT, true);
        runtimePermBtn.setOnClickListener(v -> requestInitialPermissions());
        permCard.addView(runtimePermBtn, lpMatch(0, dp(8)));

        Button appInfoBtn = makeButton("App Info (Allow Restricted Settings for SMS)", BG_INPUT, true);
        appInfoBtn.setOnClickListener(v -> {
            Intent i = new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS);
            i.setData(Uri.fromParts("package", getPackageName(), null));
            startActivity(i);
        });
        permCard.addView(appInfoBtn, lpMatch(0, 0));
        root.addView(permCard, lpMatch(0, dp(14)));

        // Logs Card
        LinearLayout logCard = card();
        logCard.addView(makeText("LOCAL ACTIVITY LOG (0 EXTERNAL SERVERS)", 11, TEXT_MUTED, true));
        logView = makeText("Ready.\n", 11, Color.parseColor("#CBD5E1"), false);
        logView.setTypeface(Typeface.MONOSPACE);
        logView.setPadding(dp(10), dp(10), dp(10), dp(10));
        logView.setBackground(roundRect(BG_INPUT, BORDER, 8));
        logCard.addView(logView, lpMatch(dp(8), 0));
        root.addView(logCard, lpMatch(0, 0));

        setContentView(scroll);
    }

    private void refreshZeroTierCard() {
        if (ztStatusView == null) return;
        boolean installed = ZeroTierHelper.isInstalled(this);
        String vpnIp = ZeroTierHelper.getActiveVpnIpv4();
        if (!vpnIp.isEmpty()) {
            ztStatusView.setText("Active • VPN IP " + vpnIp + " (auto-failover enabled)");
            ztStatusView.setTextColor(GREEN);
        } else if (installed) {
            ztStatusView.setText("ZeroTier One installed — tap 'Open ZeroTier One' to turn on your network.");
            ztStatusView.setTextColor(TEXT_MUTED);
        } else {
            ztStatusView.setText("ZeroTier One not installed — tap 'Open ZeroTier One' to install free from Play Store.");
            ztStatusView.setTextColor(TEXT_MUTED);
        }
    }

    private void showSavedPcsDialog() {
        java.util.List<Prefs.SavedPc> list = Prefs.getSavedPcs(this);
        if (list.isEmpty()) {
            Toast.makeText(this, "No saved PCs yet — pair with a laptop first!", Toast.LENGTH_SHORT).show();
            return;
        }
        String[] labels = new String[list.size()];
        for (int i = 0; i < list.size(); i++) {
            Prefs.SavedPc s = list.get(i);
            labels[i] = s.pcName + "  (" + s.host + ":" + s.port + ")";
        }
        new AlertDialog.Builder(this)
                .setTitle("Switch Saved Laptop / PC")
                .setItems(labels, (d, which) -> {
                    Prefs.SavedPc s = list.get(which);
                    Prefs.saveConnection(this, s.pcName, s.host, s.port, s.token);
                    hostInput.setText(s.host);
                    portInput.setText(String.valueOf(s.port));
                    tokenInput.setText(s.token);
                    LinkService.startServiceCompat(this, LinkService.ACTION_STOP);
                    LinkService.startServiceCompat(this, LinkService.ACTION_START);
                    appendLog("Switched active PC → " + s.pcName + " (" + s.host + ")");
                })
                .setNegativeButton("Close", null)
                .show();
    }

    private void discoverPc() {
        appendLog("Searching Wi-Fi / hotspot for all LocalLink PCs…");
        new Thread(() -> {
            java.util.List<ApiClient.DiscoveredHost> found = ApiClient.discoverAllOnLan();
            runOnUiThread(() -> {
                if (found.isEmpty()) {
                    appendLog("No PC replied on LAN broadcast. Check Wi-Fi/hotspot & Windows Firewall.");
                    Toast.makeText(this, "Not found — enter PC IP manually or use USB Quick-Pair", Toast.LENGTH_LONG).show();
                } else if (found.size() == 1) {
                    ApiClient.DiscoveredHost h = found.get(0);
                    hostInput.setText(h.host);
                    portInput.setText(String.valueOf(h.port));
                    appendLog("Found " + h.pcName + " at " + h.host + ":" + h.port);
                    Toast.makeText(this, "Found " + h.pcName + "! Enter pairing code and tap Connect.", Toast.LENGTH_SHORT).show();
                } else {
                    String[] labels = new String[found.size()];
                    for (int i = 0; i < found.size(); i++) {
                        ApiClient.DiscoveredHost h = found.get(i);
                        labels[i] = h.pcName + "  (" + h.host + ":" + h.port + ")";
                    }
                    new AlertDialog.Builder(this)
                            .setTitle("Choose a Laptop / PC (" + found.size() + " found)")
                            .setItems(labels, (d, which) -> {
                                ApiClient.DiscoveredHost h = found.get(which);
                                hostInput.setText(h.host);
                                portInput.setText(String.valueOf(h.port));
                                appendLog("Selected " + h.pcName + " at " + h.host + ":" + h.port);
                            })
                            .setNegativeButton("Cancel", null)
                            .show();
                }
            });
        }).start();
    }

    private void savePrefsOnly() {
        String h = hostInput.getText().toString().trim();
        int p = 48765;
        try { p = Integer.parseInt(portInput.getText().toString().trim()); } catch (Exception ignored) {}
        String t = tokenInput.getText().toString().trim().toUpperCase();
        Prefs.saveConnection(this, h, p, t);
    }

    private void saveAndConnect() {
        savePrefsOnly();
        if (!Prefs.isConfigured(this)) {
            Toast.makeText(this, "Enter PC IP and Pairing Code first", Toast.LENGTH_SHORT).show();
            return;
        }
        LinkService.startServiceCompat(this, LinkService.ACTION_START);
        appendLog("Connecting to " + Prefs.baseUrl(this) + "…");
    }

    private void startCam(String lens) {
        savePrefsOnly();
        if (!LinkService.isConnected()) {
            Toast.makeText(this, "Connect to your laptop first to share this phone's camera", Toast.LENGTH_SHORT).show();
            return;
        }
        if (checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[]{Manifest.permission.CAMERA}, REQ_PERMS);
            return;
        }
        Intent i = new Intent(this, LinkService.class);
        i.setAction(LinkService.ACTION_CAM_START);
        i.putExtra("lens", lens);
        if (Build.VERSION.SDK_INT >= 26) startForegroundService(i); else startService(i);
    }

    private void pickFiles() {
        savePrefsOnly();
        Intent i = new Intent(Intent.ACTION_OPEN_DOCUMENT);
        i.addCategory(Intent.CATEGORY_OPENABLE);
        i.setType("*/*");
        i.putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true);
        startActivityForResult(i, REQ_PICK_FILES);
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode == REQ_PICK_FILES && resultCode == RESULT_OK && data != null) {
            if (data.getClipData() != null) {
                ClipData cd = data.getClipData();
                for (int i = 0; i < cd.getItemCount(); i++) uploadOne(cd.getItemAt(i).getUri());
            } else if (data.getData() != null) {
                uploadOne(data.getData());
            }
        }
    }

    private void uploadOne(Uri uri) {
        appendLog("Uploading file…");
        new Thread(() -> {
            try {
                String name = ApiClient.uploadUri(getApplicationContext(), uri);
                runOnUiThread(() -> appendLog("Sent: " + name));
            } catch (Exception e) {
                runOnUiThread(() -> appendLog("Upload error: " + e.getMessage()));
            }
        }).start();
    }

    private void requestInitialPermissions() {
        if (Build.VERSION.SDK_INT >= 33) {
            requestPermissions(new String[]{
                    Manifest.permission.POST_NOTIFICATIONS,
                    Manifest.permission.CAMERA,
                    Manifest.permission.READ_PHONE_STATE,
                    Manifest.permission.READ_CALL_LOG,
                    Manifest.permission.READ_CONTACTS,
                    Manifest.permission.READ_SMS,
                    Manifest.permission.SEND_SMS,
                    Manifest.permission.RECEIVE_SMS
            }, REQ_PERMS);
        } else {
            requestPermissions(new String[]{
                    Manifest.permission.CAMERA,
                    Manifest.permission.READ_PHONE_STATE,
                    Manifest.permission.READ_CALL_LOG,
                    Manifest.permission.READ_CONTACTS,
                    Manifest.permission.READ_SMS,
                    Manifest.permission.SEND_SMS,
                    Manifest.permission.RECEIVE_SMS
            }, REQ_PERMS);
        }
    }

    @Override
    public void onStatus(boolean connected, String text) {
        runOnUiThread(() -> updateStatusBadge(connected, text));
    }

    @Override
    public void onLog(String line) {
        runOnUiThread(() -> appendLog(line));
    }

    private void updateStatusBadge(boolean conn, String text) {
        statusBadge.setText((conn ? "●  " : "○  ") + text);
        statusBadge.setTextColor(conn ? GREEN : TEXT_PRI);
        if (connModeBar != null) {
            String host = Prefs.activeHost(this);
            String vpnIp = ZeroTierHelper.getActiveVpnIpv4();
            if (conn) {
                boolean isUsb = "127.0.0.1".equals(host) || "localhost".equalsIgnoreCase(host);
                boolean isVpn = (text != null && text.contains("ZeroTier"))
                        || (!vpnIp.isEmpty() && host != null && !host.isEmpty() && host.equals(Prefs.getZeroTierPcIp(this)));
                if (isUsb) {
                    connModeBar.setText("● USB Connected");
                    connModeBar.setTextColor(GREEN);
                } else if (isVpn) {
                    connModeBar.setText("● VPN Connected (ZeroTier) • " + host);
                    connModeBar.setTextColor(Color.parseColor("#60A5FA"));
                } else {
                    connModeBar.setText("● Local Wi-Fi / Hotspot • " + host);
                    connModeBar.setTextColor(GREEN);
                }
            } else if (!vpnIp.isEmpty()) {
                connModeBar.setText("○ VPN Ready (" + vpnIp + ") • Not connected");
                connModeBar.setTextColor(Color.parseColor("#F59E0B"));
            } else {
                connModeBar.setText("○ Not connected (USB / Wi-Fi / VPN)");
                connModeBar.setTextColor(TEXT_MUTED);
            }
        }
    }

    private void appendLog(String msg) {
        String ts = new SimpleDateFormat("HH:mm:ss", Locale.US).format(new Date());
        logView.append("[" + ts + "] " + msg + "\n");
    }

    // Small UI helpers
    private LinearLayout card() {
        LinearLayout ll = new LinearLayout(this);
        ll.setOrientation(LinearLayout.VERTICAL);
        ll.setPadding(dp(16), dp(14), dp(16), dp(16));
        ll.setBackground(roundRect(BG_CARD, BORDER, 12));
        return ll;
    }

    private TextView makeText(String txt, float sp, int color, boolean bold) {
        TextView tv = new TextView(this);
        tv.setText(txt);
        tv.setTextSize(sp);
        tv.setTextColor(color);
        if (bold) tv.setTypeface(null, Typeface.BOLD);
        return tv;
    }

    private EditText makeInput(String hint, String val) {
        EditText et = new EditText(this);
        et.setHint(hint);
        et.setHintTextColor(Color.parseColor("#64748B"));
        et.setText(val);
        et.setTextColor(TEXT_PRI);
        et.setTextSize(13.5f);
        et.setSingleLine(true);
        et.setPadding(dp(12), dp(10), dp(12), dp(10));
        et.setBackground(roundRect(BG_INPUT, BORDER, 8));
        return et;
    }

    private Button makeButton(String txt, int bg, boolean bordered) {
        Button b = new Button(this);
        b.setText(txt);
        b.setAllCaps(false);
        b.setTextColor(TEXT_PRI);
        b.setTextSize(13f);
        b.setGravity(Gravity.CENTER);
        b.setBackground(roundRect(bg, bordered ? BORDER : bg, 8));
        return b;
    }

    private GradientDrawable roundRect(int fill, int stroke, int radiusDp) {
        GradientDrawable d = new GradientDrawable();
        d.setColor(fill);
        d.setCornerRadius(dp(radiusDp));
        d.setStroke(dp(1), stroke);
        return d;
    }

    private LinearLayout.LayoutParams lpMatch(int top, int bottom) {
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        lp.topMargin = top;
        lp.bottomMargin = bottom;
        return lp;
    }

    private int dp(int v) {
        return Math.round(v * getResources().getDisplayMetrics().density);
    }
}
