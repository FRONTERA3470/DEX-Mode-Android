package com.locallink.app;

import android.app.Activity;
import android.content.Intent;
import android.net.Uri;
import android.os.Bundle;
import android.widget.Toast;

import java.util.ArrayList;

public class ShareActivity extends Activity {
    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        handleIntent(getIntent());
        finish();
    }

    private void handleIntent(Intent intent) {
        if (intent == null) return;
        if (!Prefs.isConfigured(this)) {
            Toast.makeText(this, "Pair LocalLink with your laptop first", Toast.LENGTH_LONG).show();
            startActivity(new Intent(this, MainActivity.class));
            return;
        }

        String action = intent.getAction();
        String type = intent.getType();

        if (Intent.ACTION_SEND.equals(action)) {
            Uri stream = intent.getParcelableExtra(Intent.EXTRA_STREAM);
            if (stream != null) {
                uploadAsync(stream);
            } else if (type != null && type.startsWith("text/")) {
                String txt = intent.getStringExtra(Intent.EXTRA_TEXT);
                if (txt != null && !txt.isEmpty()) {
                    Toast.makeText(this, "Sending text to PC clipboard…", Toast.LENGTH_SHORT).show();
                    new Thread(() -> ApiClient.sendClipboard(getApplicationContext(), txt)).start();
                }
            }
        } else if (Intent.ACTION_SEND_MULTIPLE.equals(action)) {
            ArrayList<Uri> uris = intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM);
            if (uris != null) {
                for (Uri u : uris) uploadAsync(u);
            }
        }
    }

    private void uploadAsync(Uri uri) {
        Toast.makeText(this, "Sending to PC…", Toast.LENGTH_SHORT).show();
        new Thread(() -> {
            try {
                String name = ApiClient.uploadUri(getApplicationContext(), uri);
                LinkService.log("Shared to PC: " + name);
            } catch (Exception e) {
                LinkService.log("Share failed: " + e.getMessage());
            }
        }).start();
    }
}
