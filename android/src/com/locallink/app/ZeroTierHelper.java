package com.locallink.app;

import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.net.Uri;

import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.NetworkInterface;
import java.util.Collections;
import java.util.Enumeration;

/**
 * Clean, zero-bloat integration with the official ZeroTier One Android app (com.zerotier.one).
 * Zero bundled VPN SDKs, zero extra permissions, zero background internet requests.
 */
public final class ZeroTierHelper {
    public static final String ZT_PACKAGE = "com.zerotier.one";

    public static boolean isInstalled(Context ctx) {
        try {
            ctx.getPackageManager().getPackageInfo(ZT_PACKAGE, 0);
            return true;
        } catch (PackageManager.NameNotFoundException e) {
            return false;
        } catch (Exception e) {
            return false;
        }
    }

    /** Returns the active VPN / ZeroTier tunnel IPv4 address if one is currently up. */
    public static String getActiveVpnIpv4() {
        try {
            Enumeration<NetworkInterface> nis = NetworkInterface.getNetworkInterfaces();
            if (nis == null) return "";
            for (NetworkInterface ni : Collections.list(nis)) {
                if (!ni.isUp() || ni.isLoopback()) continue;
                String name = ni.getName() == null ? "" : ni.getName().toLowerCase();
                if (!(name.startsWith("tun") || name.startsWith("zt") || name.contains("zerotier"))) continue;
                for (InetAddress addr : Collections.list(ni.getInetAddresses())) {
                    if (addr instanceof Inet4Address && !addr.isLoopbackAddress()) {
                        String ip = addr.getHostAddress();
                        if (ip != null && !ip.startsWith("169.254.")) return ip;
                    }
                }
            }
        } catch (Exception ignored) {}
        return "";
    }

    public static boolean isValidNetworkId(String id) {
        return id != null && id.trim().matches("^[0-9a-fA-F]{16}$");
    }

    /** Launches ZeroTier One if installed, otherwise opens its Play Store listing. */
    public static void openOrInstall(Context ctx) {
        try {
            Intent launch = ctx.getPackageManager().getLaunchIntentForPackage(ZT_PACKAGE);
            if (launch != null) {
                launch.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                ctx.startActivity(launch);
                return;
            }
        } catch (Exception ignored) {}
        try {
            Intent store = new Intent(Intent.ACTION_VIEW, Uri.parse("market://details?id=" + ZT_PACKAGE));
            store.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
            ctx.startActivity(store);
        } catch (Exception e) {
            try {
                Intent web = new Intent(Intent.ACTION_VIEW,
                        Uri.parse("https://play.google.com/store/apps/details?id=" + ZT_PACKAGE));
                web.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                ctx.startActivity(web);
            } catch (Exception ignored) {}
        }
    }
}
