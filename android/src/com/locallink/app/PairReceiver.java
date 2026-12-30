package com.locallink.app;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.widget.Toast;

public class PairReceiver extends BroadcastReceiver {
    @Override
    public void onReceive(Context context, Intent intent) {
        if (intent == null || !"com.locallink.app.PAIR".equals(intent.getAction())) return;
        String host = intent.getStringExtra("host");
        int port = intent.getIntExtra("port", 48765);
        String token = intent.getStringExtra("token");
        String ztIp = intent.getStringExtra("zt_ip");
        String ztNet = intent.getStringExtra("zt_net");
        if (ztIp != null && !ztIp.trim().isEmpty()) Prefs.setZeroTierPcIp(context, ztIp);
        if (ztNet != null && !ztNet.trim().isEmpty()) Prefs.setZeroTierNetworkId(context, ztNet);
        if (host != null && token != null && !token.isEmpty()) {
            Prefs.saveConnection(context, host, port, token);
            Toast.makeText(context, "LocalLink paired to " + host + ":" + port, Toast.LENGTH_SHORT).show();
            LinkService.log("USB Quick-Pair applied → " + host + ":" + port);
            LinkService.startServiceCompat(context, LinkService.ACTION_START);
        }
    }
}
