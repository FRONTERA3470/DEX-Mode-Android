package com.locallink.app;

import android.app.Activity;
import android.app.ActivityOptions;
import android.app.AlertDialog;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.content.pm.ResolveInfo;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.Drawable;
import android.graphics.drawable.GradientDrawable;
import android.os.BatteryManager;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.util.DisplayMetrics;
import android.content.res.Configuration;
import android.hardware.display.DisplayManager;
import android.text.Editable;
import android.text.TextUtils;
import android.text.TextWatcher;
import android.view.Display;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.window.OnBackInvokedCallback;
import android.window.OnBackInvokedDispatcher;
import android.widget.BaseAdapter;
import android.widget.Button;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.GridView;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.TextView;
import android.widget.Toast;

import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.Date;
import java.util.List;
import java.util.Locale;

/**
 * Windows 11-inspired Desktop Mode shell for secondary virtual displays (USB / Wi-Fi / Hotspot).
 * Features a wallpaper desktop, centered glass taskbar, Start Menu overlay with Pinned + All apps,
 * search bar, live system tray (battery, date & clock), and zero clipped rows.
 */
public class DesktopHomeActivity extends Activity {

    private static class AppEntry {
        String label;
        String packageName;
        String activityName;
        Drawable icon;
    }

    private final List<AppEntry> allApps = new ArrayList<>();
    private final List<AppEntry> visibleApps = new ArrayList<>();
    private final Handler clockHandler = new Handler(Looper.getMainLooper());
    private AppGridAdapter adapter;

    private FrameLayout startMenuOverlay;
    private LinearLayout menuCardView;
    private GridView appGridView;
    private FrameLayout innerTaskbar;
    private boolean hideInnerBar = false;
    private LinearLayout pinnedBar;
    private EditText searchBox;
    private TextView sectionLabel;
    private TextView allAppsToggle;
    private TextView clockView;
    private TextView dateView;
    private TextView batteryView;
    private boolean showAllApps = false;
    private boolean isActivityResumed = false;
    private DisplayManager displayManager;
    private DisplayManager.DisplayListener displayListener;
    private OnBackInvokedCallback backCallback;

    private final Runnable clockTick = new Runnable() {
        @Override public void run() {
            updateSystemTray();
            clockHandler.postDelayed(this, 15000);
        }
    };

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        // Never allow DesktopHomeActivity to render on the phone's built-in Display #0!
        if (getCurrentDisplayId() == Display.DEFAULT_DISPLAY) {
            finishAndRemoveTask();
            return;
        }
        registerDisplayGuard();
        registerBackGuard();
        hideInnerBar = getIntent() != null && getIntent().getBooleanExtra("hide_inner_bar", false);
        buildWin11Desktop();
        applyInnerBarVisibility();
        applyResponsiveMenuLayout();
        handleOpenMenuIntent(getIntent(), false);
        loadAppsAsync();
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        hideInnerBar = intent != null && intent.getBooleanExtra("hide_inner_bar", false);
        applyInnerBarVisibility();
        handleOpenMenuIntent(intent, isActivityResumed);
    }

    private void handleOpenMenuIntent(Intent intent, boolean wasAlreadyResumed) {
        if (intent == null || startMenuOverlay == null) return;
        String action = intent.getStringExtra("open_menu");
        if (action == null) return;
        if ("close".equals(action)) {
            startMenuOverlay.setVisibility(View.GONE);
        } else if ("search".equals(action)) {
            startMenuOverlay.setVisibility(View.VISIBLE);
            if (searchBox != null) {
                searchBox.requestFocus();
                searchBox.setSelection(searchBox.getText().length());
            }
        } else if ("open".equals(action)) {
            startMenuOverlay.setVisibility(View.VISIBLE);
        } else if ("toggle".equals(action)) {
            if (!wasAlreadyResumed) {
                // Returning from another app (e.g. Camera) — always show Start Menu
                startMenuOverlay.setVisibility(View.VISIBLE);
            } else {
                boolean show = startMenuOverlay.getVisibility() != View.VISIBLE;
                startMenuOverlay.setVisibility(show ? View.VISIBLE : View.GONE);
            }
        }
    }

    private void applyInnerBarVisibility() {
        if (innerTaskbar != null) {
            innerTaskbar.setVisibility(hideInnerBar ? View.GONE : View.VISIBLE);
        }
        applyResponsiveMenuLayout();
    }

    // Consume Back / Esc on the Desktop shell so it NEVER drops back to OxygenOS's old launcher!
    private void handleDesktopBack() {
        if (startMenuOverlay != null && startMenuOverlay.getVisibility() == View.VISIBLE) {
            startMenuOverlay.setVisibility(View.GONE);
        }
    }

    @Override
    @SuppressWarnings("deprecation")
    public void onBackPressed() {
        handleDesktopBack();
    }

    private void registerBackGuard() {
        if (Build.VERSION.SDK_INT >= 33) {
            backCallback = this::handleDesktopBack;
            getOnBackInvokedDispatcher().registerOnBackInvokedCallback(
                    OnBackInvokedDispatcher.PRIORITY_DEFAULT, backCallback);
        }
    }

    @Override
    protected void onResume() {
        super.onResume();
        if (getCurrentDisplayId() == Display.DEFAULT_DISPLAY) {
            finishAndRemoveTask();
            return;
        }
        isActivityResumed = true;
        updateSystemTray();
        clockHandler.removeCallbacks(clockTick);
        clockHandler.postDelayed(clockTick, 15000);
    }

    @Override
    public void onConfigurationChanged(Configuration newConfig) {
        super.onConfigurationChanged(newConfig);
        if (getCurrentDisplayId() == Display.DEFAULT_DISPLAY) {
            finishAndRemoveTask();
            return;
        }
        applyResponsiveMenuLayout();
        rebuildPinnedTaskbarIcons();
    }

    private void applyResponsiveMenuLayout() {
        if (menuCardView == null || startMenuOverlay == null) return;
        DisplayMetrics dm = getResources().getDisplayMetrics();
        int reserveY = hideInnerBar ? dp(84) : dp(122);
        int menuW = Math.max(dp(280), Math.min(dp(860), Math.round(dm.widthPixels * 0.62f)));
        menuW = Math.min(menuW, Math.max(dp(260), dm.widthPixels - dp(24)));
        int menuH = Math.max(dp(220), Math.min(dp(620), dm.heightPixels - reserveY));
        FrameLayout.LayoutParams lp = (FrameLayout.LayoutParams) menuCardView.getLayoutParams();
        if (lp != null) {
            lp.width = menuW;
            lp.height = menuH;
            lp.gravity = Gravity.BOTTOM | Gravity.CENTER_HORIZONTAL;
            menuCardView.setLayoutParams(lp);
        }
        if (appGridView != null) {
            int colW = menuW < dp(460) ? dp(76) : (menuW < dp(620) ? dp(88) : dp(98));
            appGridView.setColumnWidth(colW);
        }
        startMenuOverlay.setPadding(dp(12), dp(hideInnerBar ? 16 : 24), dp(12), dp(hideInnerBar ? 16 : 70));
    }

    @Override
    protected void onDestroy() {
        if (displayManager != null && displayListener != null) {
            try { displayManager.unregisterDisplayListener(displayListener); } catch (Exception ignored) {}
        }
        if (Build.VERSION.SDK_INT >= 33 && backCallback != null) {
            try { getOnBackInvokedDispatcher().unregisterOnBackInvokedCallback(backCallback); } catch (Exception ignored) {}
        }
        super.onDestroy();
    }

    private void registerDisplayGuard() {
        try {
            displayManager = (DisplayManager) getSystemService(DISPLAY_SERVICE);
            if (displayManager == null) return;
            displayListener = new DisplayManager.DisplayListener() {
                @Override public void onDisplayAdded(int displayId) {}
                @Override public void onDisplayRemoved(int displayId) {
                    if (getCurrentDisplayId() == Display.DEFAULT_DISPLAY) finishAndRemoveTask();
                }
                @Override public void onDisplayChanged(int displayId) {
                    if (getCurrentDisplayId() == Display.DEFAULT_DISPLAY) finishAndRemoveTask();
                }
            };
            displayManager.registerDisplayListener(displayListener, clockHandler);
        } catch (Exception ignored) {}
    }

    @Override
    protected void onPause() {
        isActivityResumed = false;
        clockHandler.removeCallbacks(clockTick);
        super.onPause();
    }

    private void buildWin11Desktop() {
        FrameLayout root = new FrameLayout(this);

        // Windows 11-style dark bloom gradient wallpaper
        GradientDrawable wallpaper = new GradientDrawable(
                GradientDrawable.Orientation.TL_BR,
                new int[]{
                        Color.parseColor("#0B132B"),
                        Color.parseColor("#112240"),
                        Color.parseColor("#0D2B38"),
                        Color.parseColor("#09111A")
                });
        root.setBackground(wallpaper);

        // Clicking empty desktop closes Start Menu; right-clicking opens a Windows 11-style context menu!
        root.setOnClickListener(v -> {
            if (startMenuOverlay != null && startMenuOverlay.getVisibility() == View.VISIBLE) {
                startMenuOverlay.setVisibility(View.GONE);
            }
        });
        root.setOnContextClickListener(v -> {
            showDesktopContextMenu();
            return true;
        });

        // Subtle desktop brand watermark in top-left
        LinearLayout desktopBadge = new LinearLayout(this);
        desktopBadge.setOrientation(LinearLayout.VERTICAL);
        desktopBadge.setPadding(dp(26), dp(22), dp(20), dp(10));
        TextView deskTitle = makeText("LocalLink Desktop", 18f, Color.parseColor("#CCFFFFFF"), true);
        TextView deskSub = makeText("Display #" + getCurrentDisplayId() + "  •  Press Start below to open apps", 12f, Color.parseColor("#99CBD5E1"), false);
        desktopBadge.addView(deskTitle);
        desktopBadge.addView(deskSub);
        root.addView(desktopBadge, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT, Gravity.TOP | Gravity.START));

        // Windows 11 Centered Start Menu Overlay (starts OPEN so user immediately sees their apps!)
        startMenuOverlay = new FrameLayout(this);
        startMenuOverlay.setPadding(dp(16), dp(24), dp(16), dp(70));
        startMenuOverlay.setOnClickListener(v -> startMenuOverlay.setVisibility(View.GONE));

        LinearLayout menuCard = new LinearLayout(this);
        menuCardView = menuCard;
        menuCard.setOrientation(LinearLayout.VERTICAL);
        menuCard.setClickable(true); // prevent clicks inside menu from dismissing it
        GradientDrawable menuBg = new GradientDrawable();
        menuBg.setColor(Color.parseColor("#E61C2433"));
        menuBg.setCornerRadius(dp(14));
        menuBg.setStroke(dp(1), Color.parseColor("#4494A3B8"));
        menuCard.setBackground(menuBg);
        menuCard.setElevation(dp(16));

        // Start Menu Body
        LinearLayout menuBody = new LinearLayout(this);
        menuBody.setOrientation(LinearLayout.VERTICAL);
        menuBody.setPadding(dp(24), dp(20), dp(24), dp(12));

        // Win11 Top Search Bar
        searchBox = new EditText(this);
        searchBox.setHint("Search for apps on this device");
        searchBox.setHintTextColor(Color.parseColor("#94A3B8"));
        searchBox.setTextColor(Color.parseColor("#F8FAFC"));
        searchBox.setTextSize(13.5f);
        searchBox.setSingleLine(true);
        searchBox.setShowSoftInputOnFocus(false); // Never pop up phone's touch keyboard on desktop display
        searchBox.setPadding(dp(16), dp(10), dp(16), dp(10));
        GradientDrawable searchBg = new GradientDrawable();
        searchBg.setColor(Color.parseColor("#CC0F172A"));
        searchBg.setCornerRadius(dp(20));
        searchBg.setStroke(dp(1), Color.parseColor("#475569"));
        searchBox.setBackground(searchBg);
        LinearLayout.LayoutParams slp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        slp.bottomMargin = dp(16);
        menuBody.addView(searchBox, slp);
        searchBox.addTextChangedListener(new TextWatcher() {
            @Override public void beforeTextChanged(CharSequence s, int start, int count, int after) {}
            @Override public void onTextChanged(CharSequence s, int start, int before, int count) { applyFilter(); }
            @Override public void afterTextChanged(Editable s) {}
        });

        // Header Row: "Pinned" / "All apps" toggle
        LinearLayout headerRow = new LinearLayout(this);
        headerRow.setOrientation(LinearLayout.HORIZONTAL);
        headerRow.setGravity(Gravity.CENTER_VERTICAL);
        sectionLabel = makeText("Pinned", 13f, Color.parseColor("#F1F5F9"), true);
        headerRow.addView(sectionLabel, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));

        allAppsToggle = makeText("All apps  >", 11.5f, Color.parseColor("#E2E8F0"), true);
        allAppsToggle.setPadding(dp(12), dp(5), dp(12), dp(5));
        GradientDrawable pillBg = new GradientDrawable();
        pillBg.setColor(Color.parseColor("#33FFFFFF"));
        pillBg.setCornerRadius(dp(6));
        allAppsToggle.setBackground(pillBg);
        allAppsToggle.setOnClickListener(v -> {
            showAllApps = !showAllApps;
            applyFilter();
        });
        headerRow.addView(allAppsToggle);
        LinearLayout.LayoutParams hlp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        hlp.bottomMargin = dp(10);
        menuBody.addView(headerRow, hlp);

        // App Grid — generous padding, responsive column width, NO clipped top row!
        GridView grid = new GridView(this);
        appGridView = grid;
        grid.setNumColumns(GridView.AUTO_FIT);
        grid.setColumnWidth(dp(96));
        grid.setHorizontalSpacing(dp(8));
        grid.setVerticalSpacing(dp(12));
        grid.setStretchMode(GridView.STRETCH_SPACING_UNIFORM);
        grid.setPadding(dp(4), dp(8), dp(4), dp(16));
        grid.setClipToPadding(false);
        adapter = new AppGridAdapter();
        grid.setAdapter(adapter);
        grid.setOnItemClickListener((parent, view, position, id) -> {
            if (position >= 0 && position < visibleApps.size()) {
                startMenuOverlay.setVisibility(View.GONE);
                launchOnThisDisplay(visibleApps.get(position));
            }
        });
        menuBody.addView(grid, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));
        menuCard.addView(menuBody, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, 0, 1f));

        // Windows 11 Start Menu Bottom Footer
        LinearLayout footer = new LinearLayout(this);
        footer.setOrientation(LinearLayout.HORIZONTAL);
        footer.setGravity(Gravity.CENTER_VERTICAL);
        footer.setPadding(dp(24), dp(10), dp(24), dp(10));
        GradientDrawable footBg = new GradientDrawable();
        footBg.setColor(Color.parseColor("#B30F172A"));
        footBg.setCornerRadii(new float[]{0, 0, 0, 0, dp(14), dp(14), dp(14), dp(14)});
        footer.setBackground(footBg);

        TextView userLbl = makeText("●  LocalLink  •  " + Build.MODEL, 12f, Color.parseColor("#CBD5E1"), false);
        footer.addView(userLbl, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));

        Button refreshBtn = new Button(this);
        refreshBtn.setText("Refresh Apps");
        refreshBtn.setAllCaps(false);
        refreshBtn.setTextColor(Color.WHITE);
        refreshBtn.setTextSize(11.5f);
        GradientDrawable refBg = new GradientDrawable();
        refBg.setColor(Color.parseColor("#2563EB"));
        refBg.setCornerRadius(dp(6));
        refreshBtn.setBackground(refBg);
        refreshBtn.setPadding(dp(12), dp(4), dp(12), dp(4));
        refreshBtn.setOnClickListener(v -> loadAppsAsync());
        footer.addView(refreshBtn);

        menuCard.addView(footer, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));

        // Responsive sizing so Start Menu scales proportionally across 720p..1440p/4K & any DPI
        DisplayMetrics dm = getResources().getDisplayMetrics();
        int reserveY = hideInnerBar ? dp(84) : dp(122);
        int menuW = Math.min(Math.max(dp(280), Math.min(dp(860), Math.round(dm.widthPixels * 0.62f))), Math.max(dp(260), dm.widthPixels - dp(24)));
        int menuH = Math.max(dp(220), Math.min(dp(620), dm.heightPixels - reserveY));
        FrameLayout.LayoutParams menuLp = new FrameLayout.LayoutParams(menuW, menuH, Gravity.BOTTOM | Gravity.CENTER_HORIZONTAL);
        menuLp.bottomMargin = dp(0);
        startMenuOverlay.addView(menuCard, menuLp);
        root.addView(startMenuOverlay, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT));

        // Windows 11 Bottom Taskbar (hidden automatically when PC-side always-on taskbar is active)
        FrameLayout taskbar = new FrameLayout(this);
        innerTaskbar = taskbar;
        GradientDrawable tbBg = new GradientDrawable();
        tbBg.setColor(Color.parseColor("#E6141C29"));
        tbBg.setStroke(dp(1), Color.parseColor("#33FFFFFF"));
        taskbar.setBackground(tbBg);
        taskbar.setElevation(dp(20));

        // Centered Start + Search + Pinned Quick Icons
        LinearLayout centerGroup = new LinearLayout(this);
        centerGroup.setOrientation(LinearLayout.HORIZONTAL);
        centerGroup.setGravity(Gravity.CENTER_VERTICAL);

        View startBtn = makeWin11StartButton();
        startBtn.setOnClickListener(v -> toggleStartMenu());
        centerGroup.addView(startBtn, new LinearLayout.LayoutParams(dp(38), dp(38)));

        TextView searchPill = makeText("  Search", 12f, Color.parseColor("#CBD5E1"), false);
        searchPill.setGravity(Gravity.CENTER_VERTICAL);
        searchPill.setPadding(dp(10), dp(5), dp(14), dp(5));
        GradientDrawable spBg = new GradientDrawable();
        spBg.setColor(Color.parseColor("#26FFFFFF"));
        spBg.setCornerRadius(dp(16));
        searchPill.setBackground(spBg);
        searchPill.setOnClickListener(v -> {
            startMenuOverlay.setVisibility(View.VISIBLE);
            searchBox.requestFocus();
        });
        LinearLayout.LayoutParams spLp = new LinearLayout.LayoutParams(dp(108), dp(32));
        spLp.leftMargin = dp(8);
        spLp.rightMargin = dp(8);
        centerGroup.addView(searchPill, spLp);

        pinnedBar = new LinearLayout(this);
        pinnedBar.setOrientation(LinearLayout.HORIZONTAL);
        pinnedBar.setGravity(Gravity.CENTER_VERTICAL);
        centerGroup.addView(pinnedBar);

        taskbar.addView(centerGroup, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.MATCH_PARENT, Gravity.CENTER));

        // Right-side Windows 11 System Tray (Battery + Clock/Date)
        LinearLayout tray = new LinearLayout(this);
        tray.setOrientation(LinearLayout.HORIZONTAL);
        tray.setGravity(Gravity.CENTER_VERTICAL);
        tray.setPadding(dp(8), 0, dp(16), 0);

        batteryView = makeText("100%", 11.5f, Color.parseColor("#E2E8F0"), false);
        batteryView.setPadding(0, 0, dp(12), 0);
        tray.addView(batteryView);

        LinearLayout clockCol = new LinearLayout(this);
        clockCol.setOrientation(LinearLayout.VERTICAL);
        clockCol.setGravity(Gravity.END);
        clockView = makeText("12:00", 11.5f, Color.parseColor("#F8FAFC"), true);
        dateView = makeText("26-12-2026", 10f, Color.parseColor("#CBD5E1"), false);
        clockCol.addView(clockView);
        clockCol.addView(dateView);
        tray.addView(clockCol);

        taskbar.addView(tray, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.MATCH_PARENT, Gravity.END | Gravity.CENTER_VERTICAL));

        root.addView(taskbar, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(52), Gravity.BOTTOM));

        setContentView(root);
        updateSystemTray();
    }

    private View makeWin11StartButton() {
        LinearLayout tile = new LinearLayout(this);
        tile.setOrientation(LinearLayout.VERTICAL);
        tile.setGravity(Gravity.CENTER);
        tile.setPadding(dp(7), dp(7), dp(7), dp(7));
        GradientDrawable bg = new GradientDrawable();
        bg.setColor(Color.parseColor("#22FFFFFF"));
        bg.setCornerRadius(dp(8));
        tile.setBackground(bg);

        for (int r = 0; r < 2; r++) {
            LinearLayout row = new LinearLayout(this);
            row.setOrientation(LinearLayout.HORIZONTAL);
            for (int c = 0; c < 2; c++) {
                View sq = new View(this);
                GradientDrawable sqBg = new GradientDrawable();
                sqBg.setColor((r == 0 && c == 0) ? Color.parseColor("#60A5FA")
                        : (r == 0 && c == 1) ? Color.parseColor("#3B82F6")
                        : (r == 1 && c == 0) ? Color.parseColor("#2563EB")
                        : Color.parseColor("#10B981"));
                sqBg.setCornerRadius(dp(1));
                sq.setBackground(sqBg);
                LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(dp(9), dp(9));
                lp.setMargins(dp(1), dp(1), dp(1), dp(1));
                row.addView(sq, lp);
            }
            tile.addView(row);
        }
        return tile;
    }

    private void showDesktopContextMenu() {
        String[] items = new String[]{"Toggle Start Menu", "Refresh Apps", "Open Phone Settings"};
        new AlertDialog.Builder(this)
                .setTitle("LocalLink Desktop")
                .setItems(items, (d, which) -> {
                    if (which == 0) toggleStartMenu();
                    else if (which == 1) loadAppsAsync();
                    else if (which == 2) {
                        for (AppEntry e : allApps) {
                            if ("com.android.settings".equals(e.packageName)) {
                                launchOnThisDisplay(e);
                                break;
                            }
                        }
                    }
                })
                .show();
    }

    private void toggleStartMenu() {
        boolean show = startMenuOverlay.getVisibility() != View.VISIBLE;
        startMenuOverlay.setVisibility(show ? View.VISIBLE : View.GONE);
    }

    private void loadAppsAsync() {
        new Thread(() -> {
            PackageManager pm = getPackageManager();
            Intent main = new Intent(Intent.ACTION_MAIN);
            main.addCategory(Intent.CATEGORY_LAUNCHER);
            List<ResolveInfo> ris = pm.queryIntentActivities(main, 0);
            List<AppEntry> loaded = new ArrayList<>();
            for (ResolveInfo ri : ris) {
                if (ri.activityInfo == null) continue;
                String pkg = ri.activityInfo.packageName;
                if (getPackageName().equals(pkg)) continue;
                AppEntry e = new AppEntry();
                e.packageName = pkg;
                e.activityName = ri.activityInfo.name;
                CharSequence lbl = ri.loadLabel(pm);
                e.label = (lbl != null && lbl.length() > 0) ? lbl.toString() : pkg;
                e.icon = ri.loadIcon(pm);
                loaded.add(e);
            }
            Collections.sort(loaded, Comparator.comparing(a -> a.label.toLowerCase(Locale.ROOT)));
            runOnUiThread(() -> {
                allApps.clear();
                allApps.addAll(loaded);
                rebuildPinnedTaskbarIcons();
                applyFilter();
            });
        }).start();
    }

    private void rebuildPinnedTaskbarIcons() {
        if (pinnedBar == null) return;
        pinnedBar.removeAllViews();
        String[] preferred = new String[]{
                "com.android.chrome", "com.brave.browser", "org.mozilla.firefox", "com.microsoft.emmx",
                "com.sec.android.app.sbrowser", "com.google.android.apps.nbu.files", "com.oneplus.filemanager",
                "com.sec.android.app.myfiles", "com.android.settings", "com.google.android.apps.messaging",
                "com.whatsapp", "org.telegram.messenger", "com.oplus.camera", "com.sec.android.app.camera",
                "com.android.camera2", "com.android.vending"
        };
        int maxPinned = getResources().getDisplayMetrics().widthPixels < dp(560) ? 4 : 6;
        java.util.HashSet<String> pinnedPkgs = new java.util.HashSet<>();
        int added = 0;
        for (String pkg : preferred) {
            if (added >= maxPinned) break;
            for (AppEntry e : allApps) {
                if (pkg.equals(e.packageName) && pinnedPkgs.add(pkg)) {
                    addPinnedIcon(e);
                    added++;
                    break;
                }
            }
        }
        // Fallback so ANY brand phone gets pinned icons on the taskbar
        for (AppEntry e : allApps) {
            if (added >= maxPinned) break;
            if (pinnedPkgs.add(e.packageName)) {
                addPinnedIcon(e);
                added++;
            }
        }
    }

    private void addPinnedIcon(AppEntry e) {
        ImageView iv = new ImageView(this);
        iv.setImageDrawable(e.icon);
        iv.setPadding(dp(5), dp(5), dp(5), dp(5));
        iv.setOnClickListener(v -> launchOnThisDisplay(e));
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(dp(38), dp(38));
        lp.leftMargin = dp(4);
        lp.rightMargin = dp(4);
        pinnedBar.addView(iv, lp);
    }

    private void applyFilter() {
        String q = searchBox != null ? searchBox.getText().toString().trim().toLowerCase(Locale.ROOT) : "";
        visibleApps.clear();
        for (AppEntry e : allApps) {
            if (q.isEmpty() || e.label.toLowerCase(Locale.ROOT).contains(q) || e.packageName.toLowerCase(Locale.ROOT).contains(q)) {
                visibleApps.add(e);
            }
        }
        if (q.isEmpty() && !showAllApps && visibleApps.size() > 18) {
            visibleApps.subList(18, visibleApps.size()).clear();
        }
        if (sectionLabel != null) {
            sectionLabel.setText(!q.isEmpty() ? "Search results" : (showAllApps ? "All apps" : "Pinned"));
        }
        if (allAppsToggle != null) {
            allAppsToggle.setText(showAllApps ? "<  Back" : "All apps  >");
            allAppsToggle.setVisibility(q.isEmpty() ? View.VISIBLE : View.GONE);
        }
        if (adapter != null) adapter.notifyDataSetChanged();
    }

    private void launchOnThisDisplay(AppEntry app) {
        try {
            Intent intent = new Intent(Intent.ACTION_MAIN);
            intent.addCategory(Intent.CATEGORY_LAUNCHER);
            intent.setClassName(app.packageName, app.activityName);
            intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_RESET_TASK_IF_NEEDED);

            int displayId = getCurrentDisplayId();
            if (Build.VERSION.SDK_INT >= 26 && displayId != Display.DEFAULT_DISPLAY) {
                ActivityOptions opts = ActivityOptions.makeBasic();
                opts.setLaunchDisplayId(displayId);
                startActivity(intent, opts.toBundle());
            } else {
                startActivity(intent);
            }
        } catch (Exception e) {
            Toast.makeText(this, "Could not open " + app.label + ": " + e.getMessage(), Toast.LENGTH_LONG).show();
        }
    }

    private int getCurrentDisplayId() {
        try {
            Display d = Build.VERSION.SDK_INT >= 30 ? getDisplay() : getWindowManager().getDefaultDisplay();
            return d != null ? d.getDisplayId() : Display.DEFAULT_DISPLAY;
        } catch (Exception e) {
            return Display.DEFAULT_DISPLAY;
        }
    }

    private void updateSystemTray() {
        Date now = new Date();
        if (clockView != null) clockView.setText(new SimpleDateFormat("HH:mm", Locale.getDefault()).format(now));
        if (dateView != null) dateView.setText(new SimpleDateFormat("dd-MM-yyyy", Locale.getDefault()).format(now));
        if (batteryView != null) {
            try {
                BatteryManager bm = (BatteryManager) getSystemService(BATTERY_SERVICE);
                int pct = bm != null ? bm.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY) : -1;
                batteryView.setText(pct >= 0 ? pct + "%" : "");
            } catch (Exception ignored) {}
        }
    }

    private TextView makeText(String text, float sp, int color, boolean bold) {
        TextView tv = new TextView(this);
        tv.setText(text);
        tv.setTextSize(sp);
        tv.setTextColor(color);
        if (bold) tv.setTypeface(null, Typeface.BOLD);
        return tv;
    }

    private class AppGridAdapter extends BaseAdapter {
        @Override public int getCount() { return visibleApps.size(); }
        @Override public Object getItem(int position) { return visibleApps.get(position); }
        @Override public long getItemId(int position) { return position; }

        @Override
        public View getView(int position, View convertView, ViewGroup parent) {
            LinearLayout cell;
            ImageView iv;
            TextView tv;
            if (convertView instanceof LinearLayout) {
                cell = (LinearLayout) convertView;
                iv = (ImageView) cell.getChildAt(0);
                tv = (TextView) cell.getChildAt(1);
            } else {
                cell = new LinearLayout(DesktopHomeActivity.this);
                cell.setOrientation(LinearLayout.VERTICAL);
                cell.setGravity(Gravity.CENTER_HORIZONTAL);
                cell.setPadding(dp(6), dp(10), dp(6), dp(8));

                iv = new ImageView(DesktopHomeActivity.this);
                iv.setScaleType(ImageView.ScaleType.FIT_CENTER);
                cell.addView(iv, new LinearLayout.LayoutParams(dp(42), dp(42)));

                tv = new TextView(DesktopHomeActivity.this);
                tv.setTextColor(Color.parseColor("#F1F5F9"));
                tv.setTextSize(11.5f);
                tv.setGravity(Gravity.CENTER);
                tv.setMaxLines(2);
                tv.setEllipsize(TextUtils.TruncateAt.END);
                LinearLayout.LayoutParams tlp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
                tlp.topMargin = dp(6);
                cell.addView(tv, tlp);
            }

            AppEntry e = visibleApps.get(position);
            iv.setImageDrawable(e.icon);
            tv.setText(e.label);
            return cell;
        }
    }

    private int dp(int v) {
        return Math.round(v * getResources().getDisplayMetrics().density);
    }
}
