package com.locallink.app;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.provider.Telephony;
import android.telephony.SmsMessage;

public class SmsReceiver extends BroadcastReceiver {
    @Override
    public void onReceive(Context context, Intent intent) {
        if (intent == null || !Telephony.Sms.Intents.SMS_RECEIVED_ACTION.equals(intent.getAction())) return;
        if (!Prefs.isConfigured(context)) return;

        SmsMessage[] msgs = Telephony.Sms.Intents.getMessagesFromIntent(intent);
        if (msgs == null || msgs.length == 0) return;

        String address = "";
        StringBuilder body = new StringBuilder();
        long ts = System.currentTimeMillis();
        for (SmsMessage m : msgs) {
            if (m == null) continue;
            if (address.isEmpty() && m.getDisplayOriginatingAddress() != null)
                address = m.getDisplayOriginatingAddress();
            if (m.getMessageBody() != null)
                body.append(m.getMessageBody());
            if (m.getTimestampMillis() > 0)
                ts = m.getTimestampMillis();
        }
        final String fAddr = address;
        final String fBody = body.toString();
        final long fTs = ts;

        new Thread(() -> {
            String name = SmsHelper.lookupContactName(context, fAddr);
            ApiClient.sendIncomingSms(context, fAddr, name, fBody, fTs);
            // Also refresh thread snapshot slightly after OS writes it to Telephony DB
            try { Thread.sleep(800); } catch (InterruptedException ignored) {}
            ApiClient.sendSmsThreads(context, SmsHelper.readRecentMessages(context, 120));
        }).start();
    }
}
