package com.locallink.app;

import android.content.ContentResolver;
import android.content.ContentValues;
import android.content.Context;
import android.database.Cursor;
import android.net.Uri;
import android.os.Build;
import android.os.Environment;
import android.provider.MediaStore;
import android.provider.OpenableColumns;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.HttpURLConnection;
import java.net.InetAddress;
import java.net.InterfaceAddress;
import java.net.NetworkInterface;
import java.net.URL;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.util.Collections;
import java.util.Enumeration;

public final class ApiClient {

    public static final int DISCOVERY_PORT = 48766;

    public static class DiscoveredHost {
        public final String host;
        public final int port;
        public final String pcName;
        public final String pcId;
        public DiscoveredHost(String h, int p, String n, String id) { host = h; port = p; pcName = n; pcId = id; }
    }

    /** Discovers ALL LocalLink PCs/laptops on the current Wi-Fi or hotspot subnet. */
    public static java.util.List<DiscoveredHost> discoverAllOnLan() {
        java.util.LinkedHashMap<String, DiscoveredHost> results = new java.util.LinkedHashMap<>();
        DatagramSocket socket = null;
        try {
            socket = new DatagramSocket();
            socket.setBroadcast(true);
            socket.setSoTimeout(350);
            byte[] req = "LOCALLINK_DISCOVER".getBytes(StandardCharsets.UTF_8);

            // Global + per-interface subnet broadcast (works on any Wi-Fi or hotspot range!)
            for (int attempt = 0; attempt < 2; attempt++) {
                try {
                    socket.send(new DatagramPacket(req, req.length, InetAddress.getByName("255.255.255.255"), DISCOVERY_PORT));
                } catch (Exception ignored) {}
                Enumeration<NetworkInterface> nis = NetworkInterface.getNetworkInterfaces();
                for (NetworkInterface ni : Collections.list(nis)) {
                    if (!ni.isUp() || ni.isLoopback()) continue;
                    for (InterfaceAddress ia : ni.getInterfaceAddresses()) {
                        InetAddress bcast = ia.getBroadcast();
                        if (bcast != null) {
                            try {
                                socket.send(new DatagramPacket(req, req.length, bcast, DISCOVERY_PORT));
                            } catch (Exception ignored) {}
                        }
                    }
                }
                if (attempt == 0) {
                    try { Thread.sleep(250); } catch (InterruptedException ignored) {}
                }
            }

            long deadline = System.currentTimeMillis() + 1800;
            byte[] buf = new byte[2048];
            while (System.currentTimeMillis() < deadline) {
                try {
                    DatagramPacket resp = new DatagramPacket(buf, buf.length);
                    socket.receive(resp);
                    String msg = new String(resp.getData(), 0, resp.getLength(), StandardCharsets.UTF_8).trim();
                    if (msg.startsWith("LOCALLINK_HERE ")) {
                        JSONObject obj = new JSONObject(msg.substring("LOCALLINK_HERE ".length()));
                        int port = obj.optInt("port", 48765);
                        String name = obj.optString("pcName", "PC");
                        String pcId = obj.optString("pcId", resp.getAddress().getHostAddress());
                        String host = resp.getAddress().getHostAddress();
                        results.put(host + ":" + port, new DiscoveredHost(host, port, name, pcId));
                    }
                } catch (java.net.SocketTimeoutException ignored) {
                    // keep looping until deadline
                }
            }
        } catch (Exception ignored) {
        } finally {
            if (socket != null) socket.close();
        }
        return new java.util.ArrayList<>(results.values());
    }

    public static DiscoveredHost discoverOnLan() {
        java.util.List<DiscoveredHost> all = discoverAllOnLan();
        return all.isEmpty() ? null : all.get(0);
    }

    public static boolean pair(Context ctx) {
        return pairHost(ctx, Prefs.getHost(ctx));
    }

    public static boolean pairHost(Context ctx, String host) {
        if (host == null || host.trim().isEmpty()) return false;
        HttpURLConnection conn = null;
        try {
            JSONObject body = new JSONObject();
            body.put("deviceId", Prefs.getDeviceId(ctx));
            body.put("deviceName", Build.MANUFACTURER + " " + Build.MODEL);
            body.put("model", Build.MODEL);
            body.put("androidVersion", Build.VERSION.RELEASE);
            byte[] data = body.toString().getBytes(StandardCharsets.UTF_8);

            String urlStr = "http://" + host.trim() + ":" + Prefs.getPort(ctx) + "/api/pair";
            conn = (HttpURLConnection) new URL(urlStr).openConnection();
            conn.setConnectTimeout(4000);
            conn.setReadTimeout(6000);
            conn.setRequestMethod("POST");
            conn.setDoOutput(true);
            conn.setRequestProperty("Content-Type", "application/json; charset=utf-8");
            conn.setRequestProperty("X-LocalLink-Token", Prefs.getToken(ctx));
            conn.setFixedLengthStreamingMode(data.length);
            try (OutputStream os = conn.getOutputStream()) { os.write(data); }
            int code = conn.getResponseCode();
            if (code == 200) {
                ByteArrayOutputStream bos = new ByteArrayOutputStream();
                try (InputStream is = conn.getInputStream()) {
                    byte[] buf = new byte[2048];
                    int n;
                    while ((n = is.read(buf)) > 0) bos.write(buf, 0, n);
                }
                try {
                    JSONObject resp = new JSONObject(bos.toString("UTF-8"));
                    String ztIp = resp.optString("zeroTierIp", "").trim();
                    String ztNet = resp.optString("zeroTierNetworkId", "").trim();
                    if (!ztIp.isEmpty()) Prefs.setZeroTierPcIp(ctx, ztIp);
                    if (!ztNet.isEmpty()) Prefs.setZeroTierNetworkId(ctx, ztNet);
                } catch (Exception ignored) {}
                return true;
            }
            return false;
        } catch (Exception e) {
            return false;
        } finally {
            if (conn != null) conn.disconnect();
        }
    }

    public static boolean sendClipboard(Context ctx, String text) {
        if (!Prefs.isConfigured(ctx) || text == null || text.isEmpty()) return false;
        try {
            JSONObject body = new JSONObject();
            body.put("text", text);
            return postJson(ctx, "/api/clipboard", body) == 200;
        } catch (Exception e) {
            return false;
        }
    }

    public static void sendNotification(Context ctx, String id, String appName, String pkg, String title, String text, boolean removed, boolean canReply) {
        if (!Prefs.isConfigured(ctx) || !Prefs.isMirrorNotifs(ctx)) return;
        try {
            JSONObject body = new JSONObject();
            body.put("id", id);
            body.put("appName", appName == null ? "" : appName);
            body.put("packageName", pkg == null ? "" : pkg);
            body.put("title", title == null ? "" : title);
            body.put("text", text == null ? "" : text);
            body.put("removed", removed);
            body.put("canReply", canReply);
            postJson(ctx, "/api/notification", body);
        } catch (Exception ignored) {}
    }

    public static void sendSmsThreads(Context ctx, JSONArray messages) {
        if (!Prefs.isConfigured(ctx)) return;
        try {
            JSONObject body = new JSONObject();
            body.put("messages", messages);
            postJson(ctx, "/api/sms/threads", body);
        } catch (Exception ignored) {}
    }

    public static void sendIncomingSms(Context ctx, String address, String name, String text, long date) {
        if (!Prefs.isConfigured(ctx)) return;
        try {
            JSONObject body = new JSONObject();
            body.put("address", address == null ? "" : address);
            body.put("name", name == null ? "" : name);
            body.put("body", text == null ? "" : text);
            body.put("date", date);
            postJson(ctx, "/api/sms/incoming", body);
        } catch (Exception ignored) {}
    }

    public static void sendAudioStatus(Context ctx, int mediaVol, int mediaMax, int ringVol, int ringMax, int alarmVol, int alarmMax, boolean muted) {
        if (!Prefs.isConfigured(ctx)) return;
        try {
            JSONObject body = new JSONObject();
            body.put("mediaVol", mediaVol);
            body.put("mediaMax", mediaMax);
            body.put("ringVol", ringVol);
            body.put("ringMax", ringMax);
            body.put("alarmVol", alarmVol);
            body.put("alarmMax", alarmMax);
            body.put("muted", muted);
            postJson(ctx, "/api/audio/status", body);
        } catch (Exception ignored) {}
    }

    public static void sendCallAlert(Context ctx, String state, String number, String name) {
        if (!Prefs.isConfigured(ctx) || !Prefs.isMirrorCalls(ctx)) return;
        try {
            JSONObject body = new JSONObject();
            body.put("state", state);
            body.put("number", number == null ? "" : number);
            body.put("name", name == null ? "" : name);
            postJson(ctx, "/api/call", body);
        } catch (Exception ignored) {}
    }

    public static void sendCameraStatus(Context ctx, boolean active, String lens, String error) {
        if (!Prefs.isConfigured(ctx)) return;
        try {
            JSONObject body = new JSONObject();
            body.put("active", active);
            body.put("lens", lens == null ? "back" : lens);
            body.put("error", error == null ? "" : error);
            postJson(ctx, "/api/camera/status", body);
        } catch (Exception ignored) {}
    }

    public static int postJson(Context ctx, String path, JSONObject json) throws IOException {
        byte[] data = json.toString().getBytes(StandardCharsets.UTF_8);
        HttpURLConnection conn = (HttpURLConnection) new URL(Prefs.activeBaseUrl(ctx) + path).openConnection();
        conn.setConnectTimeout(4000);
        conn.setReadTimeout(6000);
        conn.setRequestMethod("POST");
        conn.setDoOutput(true);
        conn.setRequestProperty("Content-Type", "application/json; charset=utf-8");
        conn.setRequestProperty("X-LocalLink-Token", Prefs.getToken(ctx));
        conn.setFixedLengthStreamingMode(data.length);
        try (OutputStream os = conn.getOutputStream()) {
            os.write(data);
        }
        int code = conn.getResponseCode();
        conn.disconnect();
        return code;
    }

    public static String uploadUri(Context ctx, Uri uri) throws IOException {
        ContentResolver cr = ctx.getContentResolver();
        String name = queryFileName(cr, uri);
        long size = queryFileSize(cr, uri);
        String mime = cr.getType(uri);
        if (mime == null) mime = "application/octet-stream";

        String encodedName = URLEncoder.encode(name, "UTF-8");
        String urlStr = Prefs.activeBaseUrl(ctx) + "/api/file?name=" + encodedName + "&mime=" + URLEncoder.encode(mime, "UTF-8");
        HttpURLConnection conn = (HttpURLConnection) new URL(urlStr).openConnection();
        conn.setConnectTimeout(5000);
        conn.setReadTimeout(120000);
        conn.setRequestMethod("POST");
        conn.setDoOutput(true);
        conn.setRequestProperty("Content-Type", mime);
        conn.setRequestProperty("X-LocalLink-Token", Prefs.getToken(ctx));
        if (size > 0) conn.setFixedLengthStreamingMode(size);
        else conn.setChunkedStreamingMode(64 * 1024);

        try (InputStream is = cr.openInputStream(uri);
             OutputStream os = conn.getOutputStream()) {
            if (is == null) throw new IOException("Cannot open file stream");
            byte[] buf = new byte[64 * 1024];
            int n;
            while ((n = is.read(buf)) > 0) os.write(buf, 0, n);
            os.flush();
        }
        int code = conn.getResponseCode();
        conn.disconnect();
        if (code != 200) throw new IOException("Upload failed (HTTP " + code + ")");
        return name;
    }

    public static Uri downloadOutboxFile(Context ctx, String id, String fileName) throws IOException {
        String urlStr = Prefs.activeBaseUrl(ctx) + "/api/outbox/" + id + "?token=" + URLEncoder.encode(Prefs.getToken(ctx), "UTF-8");
        HttpURLConnection conn = (HttpURLConnection) new URL(urlStr).openConnection();
        conn.setConnectTimeout(5000);
        conn.setReadTimeout(120000);
        conn.setRequestProperty("X-LocalLink-Token", Prefs.getToken(ctx));
        if (conn.getResponseCode() != 200) {
            conn.disconnect();
            throw new IOException("HTTP " + conn.getResponseCode());
        }

        String lower = fileName.toLowerCase();
        boolean isImage = lower.endsWith(".jpg") || lower.endsWith(".jpeg") || lower.endsWith(".png") || lower.endsWith(".webp") || lower.endsWith(".gif");
        ContentValues cv = new ContentValues();
        cv.put(MediaStore.MediaColumns.DISPLAY_NAME, fileName);
        if (isImage) {
            cv.put(MediaStore.MediaColumns.RELATIVE_PATH, Environment.DIRECTORY_PICTURES + "/LocalLink");
        } else {
            cv.put(MediaStore.MediaColumns.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/LocalLink");
        }
        Uri collection = isImage ? MediaStore.Images.Media.EXTERNAL_CONTENT_URI : MediaStore.Downloads.EXTERNAL_CONTENT_URI;
        ContentResolver cr = ctx.getContentResolver();
        Uri outUri = cr.insert(collection, cv);
        if (outUri == null) throw new IOException("Failed to create MediaStore entry");

        try (InputStream is = new BufferedInputStream(conn.getInputStream());
             OutputStream os = cr.openOutputStream(outUri)) {
            if (os == null) throw new IOException("Cannot write output file");
            byte[] buf = new byte[64 * 1024];
            int n;
            while ((n = is.read(buf)) > 0) os.write(buf, 0, n);
        } finally {
            conn.disconnect();
        }

        // Ack receipt
        try {
            postJson(ctx, "/api/outbox/" + id + "/ack", new JSONObject());
        } catch (Exception ignored) {}
        return outUri;
    }

    public static void pullPendingOutbox(Context ctx) {
        if (!Prefs.isConfigured(ctx)) return;
        try {
            HttpURLConnection conn = (HttpURLConnection) new URL(Prefs.activeBaseUrl(ctx) + "/api/outbox").openConnection();
            conn.setConnectTimeout(4000);
            conn.setReadTimeout(6000);
            conn.setRequestProperty("X-LocalLink-Token", Prefs.getToken(ctx));
            if (conn.getResponseCode() != 200) { conn.disconnect(); return; }
            ByteArrayOutputStream bos = new ByteArrayOutputStream();
            try (InputStream is = conn.getInputStream()) {
                byte[] buf = new byte[4096];
                int n;
                while ((n = is.read(buf)) > 0) bos.write(buf, 0, n);
            }
            conn.disconnect();
            JSONObject obj = new JSONObject(bos.toString("UTF-8"));
            JSONArray arr = obj.optJSONArray("files");
            if (arr != null) {
                for (int i = 0; i < arr.length(); i++) {
                    JSONObject f = arr.getJSONObject(i);
                    String id = f.optString("id");
                    String name = f.optString("name", "file_" + id);
                    Uri saved = downloadOutboxFile(ctx, id, name);
                    LinkService.notifyFileReceived(ctx, name, saved);
                }
            }
        } catch (Exception ignored) {}
    }

    private static String queryFileName(ContentResolver cr, Uri uri) {
        try (Cursor c = cr.query(uri, new String[]{OpenableColumns.DISPLAY_NAME}, null, null, null)) {
            if (c != null && c.moveToFirst()) {
                String s = c.getString(0);
                if (s != null && !s.isEmpty()) return s;
            }
        } catch (Exception ignored) {}
        String last = uri.getLastPathSegment();
        return (last == null || last.isEmpty()) ? ("file_" + System.currentTimeMillis()) : last;
    }

    private static long queryFileSize(ContentResolver cr, Uri uri) {
        try (Cursor c = cr.query(uri, new String[]{OpenableColumns.SIZE}, null, null, null)) {
            if (c != null && c.moveToFirst() && !c.isNull(0)) return c.getLong(0);
        } catch (Exception ignored) {}
        return -1;
    }
}
