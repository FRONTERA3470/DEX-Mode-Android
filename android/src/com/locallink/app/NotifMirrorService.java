package com.locallink.app;

import android.app.Notification;
import android.app.RemoteInput;
import android.content.Intent;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageManager;
import android.os.Bundle;
import android.service.notification.NotificationListenerService;
import android.service.notification.StatusBarNotification;

import java.util.concurrent.ConcurrentHashMap;

public class NotifMirrorService extends NotificationListenerService {

    private static class ReplyTarget {
        final Notification.Action action;
        final RemoteInput remoteInput;
        ReplyTarget(Notification.Action a, RemoteInput r) { action = a; remoteInput = r; }
    }

    private static final ConcurrentHashMap<String, ReplyTarget> replyTargets = new ConcurrentHashMap<>();

    public static boolean sendInlineReply(android.content.Context ctx, String key, String text) {
        ReplyTarget target = replyTargets.get(key);
        if (target == null || target.action == null || target.action.actionIntent == null) return false;
        try {
            Intent fill = new Intent();
            Bundle results = new Bundle();
            results.putCharSequence(target.remoteInput.getResultKey(), text);
            RemoteInput.addResultsToIntent(new RemoteInput[]{target.remoteInput}, fill, results);
            target.action.actionIntent.send(ctx, 0, fill);
            return true;
        } catch (Exception e) {
            LinkService.log("Inline reply failed: " + e.getMessage());
            return false;
        }
    }

    @Override
    public void onNotificationPosted(StatusBarNotification sbn) {
        if (sbn == null) return;
        String pkg = sbn.getPackageName();
        if (getPackageName().equals(pkg)) return;

        Notification n = sbn.getNotification();
        if (n == null) return;
        Bundle extras = n.extras;
        if (extras == null) return;

        if ((n.flags & Notification.FLAG_ONGOING_EVENT) != 0 &&
                !Notification.CATEGORY_CALL.equals(n.category)) {
            return;
        }

        String title = charSeq(extras.getCharSequence(Notification.EXTRA_TITLE));
        String body = charSeq(extras.getCharSequence(Notification.EXTRA_TEXT));
        if (body.isEmpty()) body = charSeq(extras.getCharSequence(Notification.EXTRA_BIG_TEXT));
        final String text = body;
        if (title.isEmpty() && text.isEmpty()) return;

        String appName = resolveAppName(pkg);
        final String key = sbn.getKey();

        // Cache RemoteInput action if present so PC can reply inline (WhatsApp, Telegram, Messages, etc.)
        boolean canReply = false;
        if (n.actions != null) {
            for (Notification.Action a : n.actions) {
                RemoteInput[] ris = a.getRemoteInputs();
                if (ris != null && ris.length > 0 && a.actionIntent != null) {
                    replyTargets.put(key, new ReplyTarget(a, ris[0]));
                    canReply = true;
                    break;
                }
            }
        }
        if (!canReply) replyTargets.remove(key);

        if (Notification.CATEGORY_CALL.equals(n.category) && Prefs.isMirrorCalls(this)) {
            new Thread(() -> ApiClient.sendCallAlert(this, "RINGING", text, title)).start();
        }

        final boolean fCanReply = canReply;
        new Thread(() -> ApiClient.sendNotification(this, key, appName, pkg, title, text, false, fCanReply)).start();
    }

    @Override
    public void onNotificationRemoved(StatusBarNotification sbn) {
        if (sbn == null || getPackageName().equals(sbn.getPackageName())) return;
        final String key = sbn.getKey();
        replyTargets.remove(key);
        new Thread(() -> ApiClient.sendNotification(this, key, "", sbn.getPackageName(), "", "", true, false)).start();
    }

    private String resolveAppName(String pkg) {
        try {
            PackageManager pm = getPackageManager();
            ApplicationInfo ai = pm.getApplicationInfo(pkg, 0);
            return String.valueOf(pm.getApplicationLabel(ai));
        } catch (Exception e) {
            return pkg;
        }
    }

    private static String charSeq(CharSequence cs) {
        return cs == null ? "" : cs.toString();
    }
}
