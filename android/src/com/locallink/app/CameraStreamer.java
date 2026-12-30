package com.locallink.app;

import android.annotation.SuppressLint;
import android.content.Context;
import android.graphics.ImageFormat;
import android.hardware.camera2.CameraCaptureSession;
import android.hardware.camera2.CameraCharacteristics;
import android.hardware.camera2.CameraDevice;
import android.hardware.camera2.CameraManager;
import android.hardware.camera2.CaptureRequest;
import android.hardware.camera2.params.StreamConfigurationMap;
import android.media.Image;
import android.media.ImageReader;
import android.os.Handler;
import android.os.HandlerThread;
import android.util.Size;

import java.io.OutputStream;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.Collections;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class CameraStreamer {
    private final Context ctx;
    private final ExecutorService ctrlExec = Executors.newSingleThreadExecutor();
    private HandlerThread camThread;
    private Handler camHandler;
    private CameraDevice cameraDevice;
    private CameraCaptureSession session;
    private ImageReader imageReader;
    private Thread netThread;
    private Socket socket;
    private volatile boolean running;
    private volatile String activeLens = "back";
    private final ArrayBlockingQueue<byte[]> frameQueue = new ArrayBlockingQueue<>(2);

    public CameraStreamer(Context ctx) {
        this.ctx = ctx.getApplicationContext();
    }

    public boolean isRunning() { return running; }

    /** Non-blocking start — runs all camera HAL & socket setup off the UI thread to prevent ANRs/freezes. */
    public void start(final String lens) {
        ctrlExec.execute(() -> startInternal(lens));
    }

    /** Non-blocking stop — closes camera & sockets off the UI thread. */
    public void stop() {
        ctrlExec.execute(this::stopInternal);
    }

    @SuppressLint("MissingPermission")
    private synchronized void startInternal(String lens) {
        stopInternal();
        if (!Prefs.isConfigured(ctx) || !LinkService.isConnected()) {
            LinkService.log("Connect to your PC before sharing the phone camera");
            reportStatus(false, "PC not connected");
            return;
        }
        activeLens = "front".equalsIgnoreCase(lens) ? "front" : "back";
        running = true;
        frameQueue.clear();

        camThread = new HandlerThread("LocalLinkCam");
        camThread.start();
        camHandler = new Handler(camThread.getLooper());

        netThread = new Thread(this::networkLoop, "LocalLinkCamNet");
        netThread.start();

        try {
            CameraManager cm = (CameraManager) ctx.getSystemService(Context.CAMERA_SERVICE);
            int targetFacing = "front".equals(activeLens)
                    ? CameraCharacteristics.LENS_FACING_FRONT
                    : CameraCharacteristics.LENS_FACING_BACK;
            String camId = null;
            for (String id : cm.getCameraIdList()) {
                CameraCharacteristics cc = cm.getCameraCharacteristics(id);
                Integer facing = cc.get(CameraCharacteristics.LENS_FACING);
                if (facing != null && facing == targetFacing) { camId = id; break; }
            }
            if (camId == null && cm.getCameraIdList().length > 0) camId = cm.getCameraIdList()[0];
            if (camId == null) {
                reportStatus(false, "No camera found on device");
                stop();
                return;
            }

            CameraCharacteristics chosenCc = cm.getCameraCharacteristics(camId);
            Integer sensorObj = chosenCc.get(CameraCharacteristics.SENSOR_ORIENTATION);
            final int jpegOrientation = sensorObj != null ? sensorObj : 0;
            Size chosen = pickSize(chosenCc);

            imageReader = ImageReader.newInstance(chosen.getWidth(), chosen.getHeight(), ImageFormat.JPEG, 2);
            imageReader.setOnImageAvailableListener(reader -> {
                Image img = reader.acquireLatestImage();
                if (img == null) return;
                try {
                    ByteBuffer buf = img.getPlanes()[0].getBuffer();
                    byte[] bytes = new byte[buf.remaining()];
                    buf.get(bytes);
                    if (!frameQueue.offer(bytes)) {
                        frameQueue.poll();
                        frameQueue.offer(bytes);
                    }
                } catch (Exception ignored) {
                } finally {
                    img.close();
                }
            }, camHandler);

            cm.openCamera(camId, new CameraDevice.StateCallback() {
                @Override
                public void onOpened(CameraDevice camera) {
                    cameraDevice = camera;
                    try {
                        CaptureRequest.Builder req = camera.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW);
                        req.addTarget(imageReader.getSurface());
                        req.set(CaptureRequest.CONTROL_MODE, CaptureRequest.CONTROL_MODE_AUTO);
                        req.set(CaptureRequest.JPEG_QUALITY, (byte) 75);
                        // Ensure portrait/upright orientation instead of sideways sensor frame
                        req.set(CaptureRequest.JPEG_ORIENTATION, jpegOrientation);
                        camera.createCaptureSession(Collections.singletonList(imageReader.getSurface()),
                                new CameraCaptureSession.StateCallback() {
                                    @Override
                                    public void onConfigured(CameraCaptureSession s) {
                                        if (!running) { s.close(); return; }
                                        session = s;
                                        try {
                                            s.setRepeatingRequest(req.build(), null, camHandler);
                                            reportStatus(true, "");
                                            LinkService.log("Shared camera active (" + activeLens + " " + chosen.getWidth() + "x" + chosen.getHeight() + ")");
                                        } catch (Exception e) {
                                            reportStatus(false, e.getMessage());
                                            stop();
                                        }
                                    }

                                    @Override
                                    public void onConfigureFailed(CameraCaptureSession s) {
                                        reportStatus(false, "Camera session configuration failed");
                                        stop();
                                    }
                                }, camHandler);
                    } catch (Exception e) {
                        reportStatus(false, e.getMessage());
                        stop();
                    }
                }

                @Override
                public void onDisconnected(CameraDevice camera) {
                    reportStatus(false, "Camera disconnected");
                    stop();
                }

                @Override
                public void onError(CameraDevice camera, int error) {
                    reportStatus(false, "Camera error code " + error);
                    stop();
                }
            }, camHandler);
        } catch (SecurityException se) {
            reportStatus(false, "Camera permission not granted");
            LinkService.log("Grant Camera permission first!");
            stop();
        } catch (Exception e) {
            reportStatus(false, e.getMessage());
            stop();
        }
    }

    private void reportStatus(boolean active, String err) {
        new Thread(() -> ApiClient.sendCameraStatus(ctx, active, activeLens, err == null ? "" : err)).start();
    }

    private Size pickSize(CameraCharacteristics cc) {
        StreamConfigurationMap map = cc.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP);
        if (map == null) return new Size(640, 480);
        Size[] sizes = map.getOutputSizes(ImageFormat.JPEG);
        if (sizes == null || sizes.length == 0) return new Size(640, 480);
        Size best = sizes[0];
        int bestDiff = Integer.MAX_VALUE;
        for (Size s : sizes) {
            int diff = Math.abs(s.getWidth() - 960) + Math.abs(s.getHeight() - 720);
            if (s.getWidth() <= 1280 && diff < bestDiff) {
                bestDiff = diff;
                best = s;
            }
        }
        return best;
    }

    private void networkLoop() {
        try {
            socket = new Socket();
            socket.connect(new InetSocketAddress(Prefs.activeHost(ctx), Prefs.getPort(ctx)), 4000);
            socket.setTcpNoDelay(true);
            OutputStream os = socket.getOutputStream();
            String hdr = "POST /api/camera/stream HTTP/1.1\r\n"
                    + "Host: " + Prefs.activeHost(ctx) + ":" + Prefs.getPort(ctx) + "\r\n"
                    + "X-LocalLink-Token: " + Prefs.getToken(ctx) + "\r\n"
                    + "Content-Type: application/octet-stream\r\n"
                    + "Connection: close\r\n\r\n";
            os.write(hdr.getBytes(StandardCharsets.US_ASCII));
            os.flush();

            byte[] lenBuf = new byte[4];
            while (running) {
                byte[] frame = frameQueue.poll(1, java.util.concurrent.TimeUnit.SECONDS);
                if (frame == null) continue;
                lenBuf[0] = (byte) ((frame.length >> 24) & 0xFF);
                lenBuf[1] = (byte) ((frame.length >> 16) & 0xFF);
                lenBuf[2] = (byte) ((frame.length >> 8) & 0xFF);
                lenBuf[3] = (byte) (frame.length & 0xFF);
                os.write(lenBuf);
                os.write(frame);
                os.flush();
            }
        } catch (Exception e) {
            if (running) {
                LinkService.log("Camera stream stopped: " + e.getMessage());
                reportStatus(false, "Stream error: " + e.getMessage());
            }
        } finally {
            closeSocket();
        }
    }

    private void closeSocket() {
        try { if (socket != null) socket.close(); } catch (Exception ignored) {}
        socket = null;
    }

    private synchronized void stopInternal() {
        boolean wasRunning = running;
        running = false;
        closeSocket();
        try { if (session != null) session.close(); } catch (Exception ignored) {}
        session = null;
        try { if (cameraDevice != null) cameraDevice.close(); } catch (Exception ignored) {}
        cameraDevice = null;
        try { if (imageReader != null) imageReader.close(); } catch (Exception ignored) {}
        imageReader = null;
        if (camThread != null) {
            camThread.quitSafely();
            camThread = null;
            camHandler = null;
        }
        if (wasRunning) {
            reportStatus(false, "");
            LinkService.log("Shared camera stopped");
        }
    }
}
