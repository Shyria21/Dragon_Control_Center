package fr.dragon.control;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.graphics.Color;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.provider.Settings;
import android.view.View;
import android.view.WindowInsets;
import android.view.WindowManager;
import android.webkit.WebResourceRequest;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.FrameLayout;
import android.widget.Toast;
import java.io.IOException;
import java.net.DatagramSocket;
import java.net.HttpURLConnection;
import java.net.InetAddress;
import java.net.InterfaceAddress;
import java.net.NetworkInterface;
import java.net.URL;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.UUID;
import org.json.JSONObject;

/** Un seul écran : la page de assets/index.html, remplie par Session. */
@SuppressWarnings("deprecation")
public class MainActivity extends Activity implements Session.Env {
    static final String PAGE = "file:///android_asset/index.html";
    private WebView web;
    private FrameLayout root;
    private Session session;
    private SharedPreferences prefs;
    private ConnectivityManager net;
    private volatile Network wifi;
    private boolean pageReady;
    private String waiting, hint;

    @Override protected void onCreate(Bundle b) {
        super.onCreate(b);
        prefs = getSharedPreferences("dragon", MODE_PRIVATE);
        net = (ConnectivityManager) getSystemService(Context.CONNECTIVITY_SERVICE);
        if (Build.VERSION.SDK_INT >= 28) {
            WindowManager.LayoutParams p = getWindow().getAttributes();
            p.layoutInDisplayCutoutMode = WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES;
            getWindow().setAttributes(p);
        }
        root = new FrameLayout(this);
        root.setBackgroundColor(Color.rgb(11, 13, 18));
        root.setOnApplyWindowInsetsListener((v, i) -> { // rien sous la caméra
            if (Build.VERSION.SDK_INT >= 28 && i.getDisplayCutout() != null)
                v.setPadding(i.getDisplayCutout().getSafeInsetLeft(), i.getDisplayCutout().getSafeInsetTop(), i.getDisplayCutout().getSafeInsetRight(), i.getDisplayCutout().getSafeInsetBottom());
            else v.setPadding(0, 0, 0, 0);
            return i;
        });
        web = new WebView(this);
        web.setBackgroundColor(Color.TRANSPARENT);
        WebSettings s = web.getSettings();
        s.setJavaScriptEnabled(true);
        s.setBlockNetworkLoads(true); // la page est dans l'appli et ne charge rien d'autre
        s.setAllowFileAccess(false);
        s.setAllowContentAccess(false);
        s.setTextZoom(100);
        web.setWebViewClient(new WebViewClient() {
            @Override public void onPageFinished(WebView v, String url) { pageReady = true; if (waiting != null) push(waiting); }
            @Override public boolean shouldOverrideUrlLoading(WebView v, WebResourceRequest r) { command(r.getUrl()); return true; }
        });
        web.loadUrl(PAGE);
        root.addView(web);
        setContentView(root);
        readLink(getIntent());
    }

    @Override protected void onNewIntent(Intent i) { super.onNewIntent(i); readLink(i); }

    /** « Appli installée : l'ouvrir » sur la page d'installation : dragoncc://pc?h=192.168.1.10 */
    private void readLink(Intent i) {
        Uri u = i == null ? null : i.getData();
        if (u == null || !"dragoncc".equals(u.getScheme()) || !u.isHierarchical()) return;
        hint = u.getQueryParameter("h");
        if (session != null) session.hint(hint);
    }

    @Override protected void onStart() {
        super.onStart();
        session = new Session(this);
        if (hint != null) { session.hint(hint); hint = null; }
        Thread t = new Thread(session, "dragon");
        t.setDaemon(true);
        t.start();
    }

    @Override protected void onStop() { super.onStop(); session.stop(); }
    @Override protected void onDestroy() { root.removeAllViews(); web.destroy(); super.onDestroy(); }

    @Override public void onWindowFocusChanged(boolean on) {
        super.onWindowFocusChanged(on);
        if (on) root.setSystemUiVisibility(View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY | View.SYSTEM_UI_FLAG_FULLSCREEN | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                | View.SYSTEM_UI_FLAG_LAYOUT_STABLE | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION);
    }

    /** Liens « app:… » de la page. */
    private void command(Uri u) {
        if (!"app".equals(u.getScheme())) return;
        String c = u.getSchemeSpecificPart();
        if (c.equals("retry")) session.retry();
        else if (c.equals("cancel")) session.cancelAdding();
        else if (c.startsWith("pair/")) session.pairWith(c.substring(5));
        else if (c.equals("pcs")) {
            List<String[]> l = session.known();
            String[] names = new String[l.size() + 1];
            for (int i = 0; i < l.size(); i++) names[i] = l.get(i)[1];
            names[l.size()] = "Ajouter un autre PC…";
            new AlertDialog.Builder(this).setTitle("PC à afficher").setItems(names, (d, i) -> { if (i < l.size()) session.select(l.get(i)[0]); else session.addAnother(); }).show();
        }
    }

    private void push(String state) {
        waiting = state;
        if (!pageReady) return;
        web.evaluateJavascript("on(" + state.replace("\u2028", " ").replace("\u2029", " ") + ")", r -> {
            try { root.setBackgroundColor(Color.parseColor(r.replace("\"", ""))); } catch (RuntimeException ignored) { } // fond du design choisi sur le PC
        });
    }

    // ---------- Session.Env (appelé hors du fil d'affichage) ----------

    @Override public boolean wifi() {
        Network found = null;
        for (Network n : net.getAllNetworks()) {
            NetworkCapabilities c = net.getNetworkCapabilities(n);
            if (c != null && !c.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
                    && (c.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || c.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET))) found = n;
        }
        wifi = found;
        return found != null;
    }

    /** Par le Wi-Fi même si un VPN ou les données mobiles sont actifs. */
    @Override public HttpURLConnection open(URL url) throws IOException {
        Network n = wifi;
        if (n == null) throw new IOException("pas de Wi-Fi");
        return (HttpURLConnection) n.openConnection(url);
    }

    @Override public DatagramSocket udp() throws IOException {
        Network n = wifi;
        if (n == null) throw new IOException("pas de Wi-Fi");
        DatagramSocket s = new DatagramSocket();
        try { n.bindSocket(s); } catch (IOException e) { s.close(); throw e; }
        return s;
    }

    @Override public List<InetAddress> broadcasts() {
        List<InetAddress> l = new ArrayList<>();
        try {
            l.add(InetAddress.getByName("255.255.255.255"));
            Network n = wifi;
            String name = n == null || net.getLinkProperties(n) == null ? null : net.getLinkProperties(n).getInterfaceName();
            NetworkInterface i = name == null ? null : NetworkInterface.getByName(name);
            for (InterfaceAddress a : i == null ? Collections.<InterfaceAddress>emptyList() : i.getInterfaceAddresses()) if (a.getBroadcast() != null) l.add(a.getBroadcast());
        } catch (IOException ignored) { }
        return l;
    }

    @Override public String load() { return prefs.getString("pcs", "{}"); }
    @Override public void save(String pcs) { prefs.edit().putString("pcs", pcs).apply(); }

    @Override public synchronized String phoneId() {
        String id = prefs.getString("id", null);
        if (id == null) prefs.edit().putString("id", id = UUID.randomUUID().toString().replace("-", "")).apply();
        return id;
    }

    @Override public String phoneName() {
        String n = Settings.Global.getString(getContentResolver(), "device_name");
        return n == null || n.trim().isEmpty() ? Build.MANUFACTURER + " " + Build.MODEL : n;
    }

    @Override public int appCode() { try { return getPackageManager().getPackageInfo(getPackageName(), 0).versionCode; } catch (Exception e) { return 0; } }
    @Override public String appName() { try { return getPackageManager().getPackageInfo(getPackageName(), 0).versionName; } catch (Exception e) { return "?"; } }

    @Override public void show(String state) {
        boolean keep = false;
        try { JSONObject o = new JSONObject(state); keep = o.optString("s").equals("ok") && o.getJSONObject("d").optBoolean("keepOn"); } catch (org.json.JSONException ignored) { }
        boolean on = keep; // PC éteint : l'écran s'éteint normalement
        runOnUiThread(() -> {
            if (isDestroyed()) return;
            if (on) getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON); else getWindow().clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
            push(state);
        });
    }

    @Override public void install(byte[] apk) {
        try { InstallReceiver.install(getApplicationContext(), apk); }
        catch (IOException | RuntimeException e) { runOnUiThread(() -> Toast.makeText(this, "Mise à jour impossible : " + e.getMessage(), Toast.LENGTH_LONG).show()); }
    }
}
