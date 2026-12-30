package com.locallink.app;

import android.content.Context;
import android.content.SharedPreferences;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.List;
import java.util.UUID;

public final class Prefs {
    private static final String NAME = "locallink_prefs";

    public static class SavedPc {
        public final String pcName;
        public final String host;
        public final int port;
        public final String token;
        public SavedPc(String pcName, String host, int port, String token) {
            this.pcName = (pcName == null || pcName.isEmpty()) ? host : pcName;
            this.host = host;
            this.port = port <= 0 ? 48765 : port;
            this.token = token;
        }
    }

    private static SharedPreferences sp(Context c) {
        return c.getApplicationContext().getSharedPreferences(NAME, Context.MODE_PRIVATE);
    }

    // Random per-install local UUID (never IMEI / hardware serial / Android ID)
    public static String getDeviceId(Context c) {
        String id = sp(c).getString("device_id", "");
        if (id == null || id.isEmpty()) {
            id = UUID.randomUUID().toString().replace("-", "").substring(0, 16);
            sp(c).edit().putString("device_id", id).apply();
        }
        return id;
    }

    public static String getHost(Context c) { return sp(c).getString("host", ""); }
    public static int getPort(Context c) { return sp(c).getInt("port", 48765); }
    public static String getToken(Context c) { return sp(c).getString("token", ""); }
    public static String getZeroTierNetworkId(Context c) { return sp(c).getString("zt_network_id", ""); }
    public static String getZeroTierPcIp(Context c) { return sp(c).getString("zt_pc_ip", ""); }
    public static void setZeroTierNetworkId(Context c, String id) { sp(c).edit().putString("zt_network_id", id == null ? "" : id.trim().toLowerCase()).apply(); }
    public static void setZeroTierPcIp(Context c, String ip) { sp(c).edit().putString("zt_pc_ip", ip == null ? "" : ip.trim()).apply(); }
    public static boolean isMirrorNotifs(Context c) { return sp(c).getBoolean("mirror_notifs", true); }
    public static boolean isMirrorCalls(Context c) { return sp(c).getBoolean("mirror_calls", true); }

    public static void saveConnection(Context c, String host, int port, String token) {
        saveConnection(c, null, host, port, token);
    }

    public static void saveConnection(Context c, String pcName, String host, int port, String token) {
        String h = host == null ? "" : host.trim();
        int p = port <= 0 ? 48765 : port;
        String t = token == null ? "" : token.trim().toUpperCase();
        sp(c).edit()
                .putString("host", h)
                .putInt("port", p)
                .putString("token", t)
                .apply();
        if (!h.isEmpty() && !t.isEmpty()) {
            addOrUpdateSavedPc(c, pcName, h, p, t);
        }
    }

    public static List<SavedPc> getSavedPcs(Context c) {
        List<SavedPc> out = new ArrayList<>();
        try {
            String raw = sp(c).getString("saved_pcs", "[]");
            JSONArray arr = new JSONArray(raw);
            for (int i = 0; i < arr.length(); i++) {
                JSONObject o = arr.getJSONObject(i);
                out.add(new SavedPc(
                        o.optString("pcName", ""),
                        o.optString("host", ""),
                        o.optInt("port", 48765),
                        o.optString("token", "")
                ));
            }
        } catch (Exception ignored) {}
        return out;
    }

    public static void addOrUpdateSavedPc(Context c, String pcName, String host, int port, String token) {
        try {
            List<SavedPc> list = getSavedPcs(c);
            JSONArray arr = new JSONArray();
            JSONObject first = new JSONObject();
            String label = (pcName == null || pcName.isEmpty()) ? host : pcName;
            first.put("pcName", label);
            first.put("host", host);
            first.put("port", port);
            first.put("token", token);
            arr.put(first);

            for (SavedPc s : list) {
                if (s.host.equals(host) && s.port == port) continue;
                if (arr.length() >= 10) break;
                JSONObject o = new JSONObject();
                o.put("pcName", s.pcName);
                o.put("host", s.host);
                o.put("port", s.port);
                o.put("token", s.token);
                arr.put(o);
            }
            sp(c).edit().putString("saved_pcs", arr.toString()).apply();
        } catch (Exception ignored) {}
    }

    public static void removeSavedPc(Context c, String host, int port) {
        try {
            List<SavedPc> list = getSavedPcs(c);
            JSONArray arr = new JSONArray();
            for (SavedPc s : list) {
                if (s.host.equals(host) && s.port == port) continue;
                JSONObject o = new JSONObject();
                o.put("pcName", s.pcName);
                o.put("host", s.host);
                o.put("port", s.port);
                o.put("token", s.token);
                arr.put(o);
            }
            sp(c).edit().putString("saved_pcs", arr.toString()).apply();
        } catch (Exception ignored) {}
    }

    public static void setMirrorNotifs(Context c, boolean v) { sp(c).edit().putBoolean("mirror_notifs", v).apply(); }
    public static void setMirrorCalls(Context c, boolean v) { sp(c).edit().putBoolean("mirror_calls", v).apply(); }

    public static boolean isConfigured(Context c) {
        return !getHost(c).isEmpty() && !getToken(c).isEmpty();
    }

    public static String baseUrl(Context c) {
        return "http://" + getHost(c) + ":" + getPort(c);
    }

    public static String activeHost(Context c) {
        String live = LinkService.getConnectedHost();
        return (live != null && !live.isEmpty()) ? live : getHost(c);
    }

    public static String activeBaseUrl(Context c) {
        return "http://" + activeHost(c) + ":" + getPort(c);
    }
}
