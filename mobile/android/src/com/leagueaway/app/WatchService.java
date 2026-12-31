package com.leagueaway.app;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.ServiceInfo;
import android.graphics.drawable.Icon;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.PowerManager;
import android.os.SystemClock;
import org.json.JSONException;
import org.json.JSONObject;

/** Uygulama arka plandayken bilgisayarı dinler; maç bulununca düğmeli bildirim gösterir. */
public class WatchService extends Service {
    static final String WAIT = "bekle", FOUND = "mac";
    private static final int WAIT_ID = 1, FOUND_ID = 2;
    /** Bilgisayar ya da LoL bu kadar süre yoksa dinlemeyi bırak. */
    private static final long GIVE_UP = 10 * 60_000;

    private final Handler main = new Handler(Looper.getMainLooper());
    private NotificationManager notes;
    private PowerManager.WakeLock cpu;
    private WifiManager.WifiLock wifi;
    private Thread loop;
    private volatile boolean stopped;
    private volatile String state = "";
    private volatile java.net.HttpURLConnection open;

    // Android, başlatılan hizmetin mutlaka bildirim göstermesini ister; o yüzden daha başlamadan durdurulmaz.
    private static volatile boolean wanted;
    private static volatile WatchService running;

    static void stop() { wanted = false; WatchService s = running; if (s != null) s.stopSelf(); }

    static void start(Context c) {
        wanted = true;
        Intent i = new Intent(c, WatchService.class);
        if (Build.VERSION.SDK_INT >= 26) c.startForegroundService(i); else c.startService(i);
    }

    static void channels(Context c) {
        if (Build.VERSION.SDK_INT < 26) return;
        NotificationManager n = c.getSystemService(NotificationManager.class);
        NotificationChannel quiet = new NotificationChannel(WAIT, "Arka planda bekleme", NotificationManager.IMPORTANCE_MIN);
        quiet.setShowBadge(false);
        NotificationChannel loud = new NotificationChannel(FOUND, "Maç bulundu", NotificationManager.IMPORTANCE_HIGH);
        loud.enableVibration(true);
        loud.setVibrationPattern(new long[]{0, 400, 150, 400, 150, 400});
        loud.setLockscreenVisibility(Notification.VISIBILITY_PUBLIC);
        n.createNotificationChannel(quiet);
        n.createNotificationChannel(loud);
    }

    @Override public void onCreate() {
        super.onCreate();
        notes = (NotificationManager) getSystemService(NOTIFICATION_SERVICE);
        channels(this);
        cpu = ((PowerManager) getSystemService(POWER_SERVICE)).newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "leagueaway:mac");
        cpu.setReferenceCounted(false);
        wifi = ((WifiManager) getApplicationContext().getSystemService(WIFI_SERVICE)).createWifiLock(
                WifiManager.WIFI_MODE_FULL_HIGH_PERF, "leagueaway:mac");
        wifi.setReferenceCounted(false);
    }

    @Override public int onStartCommand(Intent i, int flags, int id) {
        waiting();
        running = this;
        String answer = i == null ? null : i.getAction();
        if ("accept".equals(answer) || "decline".equals(answer)) reply(answer);
        if (!wanted) { stopSelf(); return START_NOT_STICKY; }
        if (loop == null) { loop = new Thread(this::listen, "dinle"); loop.start(); }
        return START_NOT_STICKY;
    }

    @Override public IBinder onBind(Intent i) { return null; }

    @Override public void onTaskRemoved(Intent i) { stopSelf(); } // uygulama kapatıldı

    @Override public void onDestroy() {
        stopped = true; running = null;
        if (loop != null) loop.interrupt();
        java.net.HttpURLConnection c = open;
        if (c != null) new Thread(c::disconnect).start();
        notes.cancel(FOUND_ID);
        hold(false);
        super.onDestroy();
    }

    private void listen() {
        long seen = SystemClock.elapsedRealtime();
        while (!stopped) {
            String now = "";
            Reply r = call("/api/alert?known=" + state, null, 32_000);
            if (stopped) return;
            if (r.code == 401) { stopSelf(); return; }
            if (r.code == 200) try { now = new JSONObject(r.text).optString("state"); } catch (JSONException ignored) { }
            boolean alive = !now.isEmpty() && !"off".equals(now);
            if (alive) seen = SystemClock.elapsedRealtime();
            else if (SystemClock.elapsedRealtime() - seen > GIVE_UP) { stopSelf(); return; }
            if (now.isEmpty()) { pause(3000); continue; }
            if (!now.equals(state)) { state = now; String s = now; main.post(() -> show(s)); }
        }
    }

    private void show(String s) {
        if (stopped) return;
        // Sıradayken telefon uyumasın ki bildirim gecikmesin; diğer zamanlarda pil harcamaz.
        hold("Matchmaking".equals(s) || "ReadyCheck".equals(s) || "ask".equals(s));
        if (!"ask".equals(s)) { waiting(); return; }
        front(FOUND_ID, builder(FOUND).setContentTitle("Maç bulundu").setContentText("Kabul ediyor musun?")
                .setCategory(Notification.CATEGORY_CALL).setPriority(Notification.PRIORITY_MAX).setVisibility(Notification.VISIBILITY_PUBLIC)
                .setVibrate(new long[]{0, 400, 150, 400, 150, 400}).setAutoCancel(true).setContentIntent(openApp())
                .addAction(button("Reddet", "decline", 1)).addAction(button("Kabul et", "accept", 2)).build());
    }

    private void waiting() { front(WAIT_ID, builder(WAIT).setContentTitle("Maç bekleniyor").setContentIntent(openApp()).setOngoing(true).build()); }

    /** Tek bildirim durur: ikisi birden olunca Android onları katlayıp düğmeleri saklıyor. */
    private void front(int id, Notification n) {
        if (Build.VERSION.SDK_INT >= 29) startForeground(id, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE); else startForeground(id, n);
    }

    private void reply(String answer) {
        new Thread(() -> {
            Reply r = call("/api/do/" + answer, "{}", 6000);
            if (r.code == 200 || stopped) return;
            main.post(() -> { if (!stopped) front(FOUND_ID, builder(FOUND).setContentTitle("Yanıt gönderilemedi").setContentText("Uygulamayı aç").setAutoCancel(true).setContentIntent(openApp()).build()); });
        }).start();
    }

    private Notification.Builder builder(String channel) {
        Notification.Builder b = Build.VERSION.SDK_INT >= 26 ? new Notification.Builder(this, channel) : new Notification.Builder(this);
        return b.setSmallIcon(R.drawable.bildirim).setColor(0xffe2be74).setShowWhen(false);
    }

    private PendingIntent openApp() {
        return PendingIntent.getActivity(this, 0, new Intent(this, MainActivity.class).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_SINGLE_TOP), PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
    }

    private Notification.Action button(String text, String action, int id) {
        Intent i = new Intent(this, WatchService.class).setAction(action);
        PendingIntent p = PendingIntent.getService(this, id, i, PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
        return new Notification.Action.Builder((Icon) null, text, p).build();
    }

    private void hold(boolean on) {
        if (on) { cpu.acquire(60 * 60_000L); wifi.acquire(); }
        else { if (cpu.isHeld()) cpu.release(); if (wifi.isHeld()) wifi.release(); }
    }

    private static void pause(long ms) { try { Thread.sleep(ms); } catch (InterruptedException e) { Thread.currentThread().interrupt(); } }

    static class Reply { int code; String text = ""; }

    private Reply call(String path, String body, int timeout) {
        SharedPreferences p = getSharedPreferences("lot", MODE_PRIVATE);
        Reply r = new Reply();
        java.net.HttpURLConnection c = null;
        try {
            c = (java.net.HttpURLConnection) new java.net.URL("http://" + p.getString("host", "") + path).openConnection();
            if (body == null) open = c;
            c.setConnectTimeout(4000); c.setReadTimeout(timeout); c.setUseCaches(false); c.setInstanceFollowRedirects(false);
            c.setRequestProperty("Cookie", "lot=" + p.getString("token", ""));
            if (body != null) { c.setRequestMethod("POST"); c.setDoOutput(true); c.getOutputStream().write(body.getBytes(java.nio.charset.StandardCharsets.UTF_8)); }
            r.code = c.getResponseCode();
            if (r.code == 200) try (java.util.Scanner s = new java.util.Scanner(c.getInputStream(), "UTF-8")) { r.text = s.useDelimiter("\\A").hasNext() ? s.next() : ""; }
        } catch (java.io.IOException | RuntimeException e) { r.code = 0; }
        finally { if (body == null) open = null; if (c != null) c.disconnect(); }
        return r;
    }
}
