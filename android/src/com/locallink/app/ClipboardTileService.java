package com.locallink.app;

import android.service.quicksettings.Tile;
import android.service.quicksettings.TileService;
import android.widget.Toast;

public class ClipboardTileService extends TileService {
    @Override
    public void onStartListening() {
        Tile t = getQsTile();
        if (t != null) {
            t.setState(LinkService.isConnected() ? Tile.STATE_ACTIVE : Tile.STATE_INACTIVE);
            t.updateTile();
        }
    }

    @Override
    public void onClick() {
        if (!Prefs.isConfigured(this)) {
            Toast.makeText(this, "Open LocalLink to pair with your PC first", Toast.LENGTH_SHORT).show();
            return;
        }
        LinkService.sendCurrentClipboard(this);
        Toast.makeText(this, "Sending clipboard to PC…", Toast.LENGTH_SHORT).show();
    }
}
