package com.locallink.app;

import android.content.Context;
import android.database.Cursor;
import android.net.Uri;
import android.os.Build;
import android.provider.ContactsContract;
import android.provider.Telephony;
import android.telephony.SmsManager;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.Map;

public final class SmsHelper {

    public static String lookupContactName(Context ctx, String number) {
        if (number == null || number.isEmpty()) return "";
        try {
            Uri uri = Uri.withAppendedPath(ContactsContract.PhoneLookup.CONTENT_FILTER_URI, Uri.encode(number));
            try (Cursor c = ctx.getContentResolver().query(uri,
                    new String[]{ContactsContract.PhoneLookup.DISPLAY_NAME}, null, null, null)) {
                if (c != null && c.moveToFirst()) return c.getString(0);
            }
        } catch (Exception ignored) {}
        return "";
    }

    public static JSONArray readRecentMessages(Context ctx, int limit) {
        JSONArray result = new JSONArray();
        try {
            String[] proj = new String[]{
                    Telephony.Sms._ID,
                    Telephony.Sms.THREAD_ID,
                    Telephony.Sms.ADDRESS,
                    Telephony.Sms.BODY,
                    Telephony.Sms.DATE,
                    Telephony.Sms.TYPE
            };
            Map<String, String> nameCache = new LinkedHashMap<>();
            try (Cursor c = ctx.getContentResolver().query(
                    Telephony.Sms.CONTENT_URI, proj, null, null, Telephony.Sms.DATE + " DESC")) {
                if (c == null) return result;
                int count = 0;
                while (c.moveToNext() && count < limit) {
                    String addr = c.getString(2);
                    if (addr == null) addr = "Unknown";
                    String name = nameCache.get(addr);
                    if (name == null) {
                        name = lookupContactName(ctx, addr);
                        nameCache.put(addr, name);
                    }
                    JSONObject m = new JSONObject();
                    m.put("id", c.getString(0));
                    m.put("threadId", c.getLong(1));
                    m.put("address", addr);
                    m.put("name", name);
                    m.put("body", c.getString(3) == null ? "" : c.getString(3));
                    m.put("date", c.getLong(4));
                    // type 1 = inbox (received), 2 = sent
                    m.put("incoming", c.getInt(5) == Telephony.Sms.MESSAGE_TYPE_INBOX);
                    result.put(m);
                    count++;
                }
            }
        } catch (SecurityException se) {
            LinkService.log("SMS permission required to read messages");
        } catch (Exception e) {
            LinkService.log("SMS read error: " + e.getMessage());
        }
        return result;
    }

    public static boolean sendSms(Context ctx, String address, String body) {
        if (address == null || address.trim().isEmpty() || body == null || body.isEmpty()) return false;
        try {
            SmsManager sm = Build.VERSION.SDK_INT >= 31
                    ? ctx.getSystemService(SmsManager.class)
                    : SmsManager.getDefault();
            if (sm == null) sm = SmsManager.getDefault();
            ArrayList<String> parts = sm.divideMessage(body);
            if (parts.size() > 1) {
                sm.sendMultipartTextMessage(address.trim(), null, parts, null, null);
            } else {
                sm.sendTextMessage(address.trim(), null, body, null, null);
            }
            LinkService.log("SMS sent to " + address.trim());
            return true;
        } catch (SecurityException se) {
            LinkService.log("Grant SEND_SMS permission (or Allow restricted settings) first");
            return false;
        } catch (Exception e) {
            LinkService.log("SMS send failed: " + e.getMessage());
            return false;
        }
    }
}
