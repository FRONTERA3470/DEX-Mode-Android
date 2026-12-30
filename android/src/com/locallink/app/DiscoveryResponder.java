package com.locallink.app;

import android.content.Context;
import android.os.Build;

import org.json.JSONObject;

import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetSocketAddress;
import java.nio.charset.StandardCharsets;

/**
 * Listens on UDP 48768 strictly on the local Wi-Fi / hotspot so the PC's "Scan Wi-Fi"
 * button can automatically discover this phone (even before pairing).
 * Pairing invites ALWAYS require explicit user confirmation in MainActivity.
 */
public final class DiscoveryResponder {
    public static final int PHONE_DISCOVERY_PORT = 48768;

    public interface InviteListener {
        void onInvite(String host, int port, String token, String pcName);
    }

    private static volatile Thread listenerThread;
    private static volatile DatagramSocket socket;
    private static volatile boolean running;
    private static volatile InviteListener inviteListener;

    public static void setInviteListener(InviteListener l) { inviteListener = l; }

    public static synchronized void ensureRunning(Context ctx) {
        if (running) return;
        final Context appCtx = ctx.getApplicationContext();
        running = true;
        listenerThread = new Thread(() -> loop(appCtx), "LocalLinkDiscover");
        listenerThread.start();
    }

    public static synchronized void stop() {
        running = false;
        try { if (socket != null) socket.close(); } catch (Exception ignored) {}
        socket = null;
        listenerThread = null;
    }

    private static void loop(Context ctx) {
        try {
            DatagramSocket s = new DatagramSocket(null);
            s.setReuseAddress(true);
            s.bind(new InetSocketAddress(PHONE_DISCOVERY_PORT));
            socket = s;

            byte[] buf = new byte[4096];
            while (running) {
                DatagramPacket pkt = new DatagramPacket(buf, buf.length);
                s.receive(pkt);
                String msg = new String(pkt.getData(), 0, pkt.getLength(), StandardCharsets.UTF_8).trim();

                if (msg.startsWith("LOCALLINK_FIND_PHONE")) {
                    JSONObject reply = new JSONObject();
                    reply.put("app", "LocalLink");
                    reply.put("deviceId", Prefs.getDeviceId(ctx));
                    reply.put("deviceName", Build.MANUFACTURER + " " + Build.MODEL);
                    reply.put("model", Build.MODEL);
                    reply.put("androidVersion", Build.VERSION.RELEASE);
                    reply.put("paired", LinkService.isConnected());
                    reply.put("configured", Prefs.isConfigured(ctx));
                    reply.put("port", Prefs.getPort(ctx));
                    byte[] out = ("LOCALLINK_PHONE " + reply.toString()).getBytes(StandardCharsets.UTF_8);
                    s.send(new DatagramPacket(out, out.length, pkt.getAddress(), pkt.getPort()));
                } else if (msg.startsWith("LOCALLINK_INVITE ")) {
                    JSONObject inv = new JSONObject(msg.substring("LOCALLINK_INVITE ".length()));
                    String host = inv.optString("host", pkt.getAddress().getHostAddress());
                    int port = inv.optInt("port", 48765);
                    String token = inv.optString("token", "");
                    String pcName = inv.optString("pcName", "PC");
                    if (!host.isEmpty() && !token.isEmpty()) {
                        InviteListener l = inviteListener;
                        if (l != null) {
                            l.onInvite(host, port, token, pcName);
                        } else {
                            LinkService.notifyPairingInvite(ctx, host, port, token, pcName);
                        }
                    }
                }
            }
        } catch (Exception ignored) {
        } finally {
            running = false;
            try { if (socket != null) socket.close(); } catch (Exception ignored) {}
            socket = null;
        }
    }
}
