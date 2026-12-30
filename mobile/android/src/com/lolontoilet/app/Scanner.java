package com.lolontoilet.app;

import android.annotation.SuppressLint;
import android.app.Activity;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.SurfaceTexture;
import android.hardware.Camera;
import android.view.Gravity;
import android.view.TextureView;
import android.view.View;
import android.widget.FrameLayout;
import android.widget.TextView;
import com.google.zxing.BarcodeFormat;
import com.google.zxing.BinaryBitmap;
import com.google.zxing.DecodeHintType;
import com.google.zxing.NotFoundException;
import com.google.zxing.PlanarYUVLuminanceSource;
import com.google.zxing.ReaderException;
import com.google.zxing.common.HybridBinarizer;
import com.google.zxing.qrcode.QRCodeReader;
import java.io.IOException;
import java.util.Collections;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/** Tam ekran QR okuyucu. Görüntü yalnızca telefonda çözülür, hiçbir yere kaydedilmez. */
@SuppressWarnings("deprecation")
@SuppressLint("ViewConstructor")
final class Scanner extends FrameLayout implements TextureView.SurfaceTextureListener, Camera.PreviewCallback {
    interface Result { void done(String text); }  // null: vazgeçildi, "": kamera açılamadı

    private final Result result;
    private final TextureView preview;
    private final ExecutorService worker = Executors.newSingleThreadExecutor();
    private final Map<DecodeHintType, Object> hints = Collections.singletonMap(DecodeHintType.POSSIBLE_FORMATS, Collections.singletonList(BarcodeFormat.QR_CODE));
    private Camera camera;
    private int width, height;
    private boolean finished;

    Scanner(Activity a, Result result) {
        super(a);
        this.result = result;
        setBackgroundColor(0xff000000);
        setClickable(true);
        preview = new TextureView(a);
        preview.setSurfaceTextureListener(this);
        addView(preview, new LayoutParams(-1, -1, Gravity.CENTER));
        float dp = getResources().getDisplayMetrics().density;
        addView(new View(a) {
            final Paint shade = new Paint(), line = new Paint(Paint.ANTI_ALIAS_FLAG);
            @Override protected void onDraw(Canvas c) {
                float s = Math.min(getWidth(), getHeight()) * .68f, l = (getWidth() - s) / 2, t = (getHeight() - s) / 2, r = l + s, b = t + s;
                shade.setColor(0xaa090e17);
                c.drawRect(0, 0, getWidth(), t, shade); c.drawRect(0, b, getWidth(), getHeight(), shade);
                c.drawRect(0, t, l, b, shade); c.drawRect(r, t, getWidth(), b, shade);
                line.setColor(0xffe2be74); line.setStyle(Paint.Style.STROKE); line.setStrokeWidth(3 * dp);
                c.drawRoundRect(l, t, r, b, 22 * dp, 22 * dp, line);
            }
        }, new LayoutParams(-1, -1));
        TextView cancel = new TextView(a);
        cancel.setText("Vazgeç"); cancel.setTextSize(18); cancel.setTextColor(0xfff1ece0); cancel.setGravity(Gravity.CENTER);
        cancel.setPadding((int) (32 * dp), (int) (16 * dp), (int) (32 * dp), (int) (16 * dp));
        cancel.setOnClickListener(v -> finish(null));
        LayoutParams p = new LayoutParams(-2, -2, Gravity.BOTTOM | Gravity.CENTER_HORIZONTAL);
        p.bottomMargin = (int) (36 * dp);
        addView(cancel, p);
    }

    void finish(String text) {
        if (finished) return;
        finished = true;
        stop();
        worker.shutdownNow();
        result.done(text);
    }

    private void stop() {
        if (camera == null) return;
        camera.setPreviewCallbackWithBuffer(null); camera.stopPreview(); camera.release(); camera = null;
    }

    @Override public void onSurfaceTextureAvailable(SurfaceTexture s, int w, int h) {
        try {
            camera = Camera.open();
            if (camera == null) { finish(""); return; }
            Camera.Parameters q = camera.getParameters();
            Camera.Size best = null;
            for (Camera.Size z : q.getSupportedPreviewSizes())
                if (best == null || Math.abs(z.width * z.height - 1280 * 720) < Math.abs(best.width * best.height - 1280 * 720)) best = z;
            width = best.width; height = best.height;
            q.setPreviewSize(width, height);
            if (q.getSupportedFocusModes().contains(Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE)) q.setFocusMode(Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE);
            camera.setParameters(q);
            Camera.CameraInfo info = new Camera.CameraInfo();
            Camera.getCameraInfo(0, info);
            camera.setDisplayOrientation(info.orientation % 360); // uygulama hep dikey
            // Görüntü ezilmeden ekranı doldursun.
            float scale = Math.max(w / (float) height, h / (float) width);
            preview.setLayoutParams(new LayoutParams((int) (height * scale), (int) (width * scale), Gravity.CENTER));
            camera.setPreviewTexture(s);
            camera.addCallbackBuffer(new byte[width * height * 3 / 2]);
            camera.setPreviewCallbackWithBuffer(this);
            camera.startPreview();
        } catch (IOException | RuntimeException e) { finish(""); }
    }

    @Override public void onPreviewFrame(byte[] data, Camera c) {
        if (finished) return;
        worker.execute(() -> {
            String text = null;
            try {
                text = new QRCodeReader().decode(new BinaryBitmap(new HybridBinarizer(new PlanarYUVLuminanceSource(data, width, height, 0, 0, width, height, false))), hints).getText();
            } catch (NotFoundException ignored) {
            } catch (ReaderException ignored) { }
            String found = text;
            post(() -> {
                if (found != null && MainActivity.LINK.matcher(found).matches()) finish(found);
                else if (camera != null) camera.addCallbackBuffer(data);
            });
        });
    }

    @Override public void onSurfaceTextureSizeChanged(SurfaceTexture s, int w, int h) { }
    @Override public boolean onSurfaceTextureDestroyed(SurfaceTexture s) { finish(null); return true; }
    @Override public void onSurfaceTextureUpdated(SurfaceTexture s) { }
}
