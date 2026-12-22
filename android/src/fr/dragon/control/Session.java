package fr.dragon.control;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.HttpURLConnection;
import java.net.InetAddress;
import java.net.SocketTimeoutException;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collection;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

/** Trouve le PC sur le Wi-Fi, se fait accepter, puis lit les valeurs chaque seconde. Aucun code Android ici : testé sur PC. */
final class Session implements Runnable {
    static final int PORT = 47810;
    private static final int MAX_DATA = 512 * 1024, MAX_APK = 20 * 1024 * 1024;

    /** Ce que le téléphone fournit. */
    interface Env {
        /** Le téléphone est en Wi-Fi (jamais les données mobiles). */
        boolean wifi();
        HttpURLConnection open(URL url) throws IOException;
        DatagramSocket udp() throws IOException;
        List<InetAddress> broadcasts();
        String load();
        void save(String pcs);
        String phoneId();
        String phoneName();
        int appCode();
        String appName();
        void show(String state);
        void install(byte[] apk) throws IOException;
    }

    private static final class Refused extends IOException { }

    private final Env env;
    private final Map<String, JSONObject> pcs = new LinkedHashMap<>(); // PC acceptés : id -> {id, name, host, key}
    private volatile boolean stop;
    private final Object bell = new Object();
    private String current, hint, chosen, lastPush = "";
    private boolean adding, refused;

    Session(Env env) {
        this.env = env;
        try {
            JSONObject o = new JSONObject(env.load());
            current = o.optString("current", null);
            JSONArray a = o.getJSONArray("pcs");
            for (int i = 0; i < a.length(); i++) pcs.put(a.getJSONObject(i).getString("id"), a.getJSONObject(i));
        } catch (JSONException | RuntimeException ignored) { }
    }

    // ---------- Commandes de l'écran ----------

    void stop() { stop = true; ring(); }
    /** Adresse donnée par la page d'installation. Ignorée si elle n'est pas sur un réseau local. */
    synchronized void hint(String host) { if (isPrivate(host)) { hint = host; refused = false; if (!pcs.isEmpty() && !knows(host)) adding = true; ring(); } }
    synchronized void select(String id) { if (pcs.containsKey(id)) { current = id; adding = false; store(); ring(); } }
    synchronized void addAnother() { adding = true; chosen = null; refused = false; ring(); }
    synchronized void pairWith(String id) { chosen = id; refused = false; ring(); }
    synchronized void retry() { refused = false; ring(); }
    synchronized void cancelAdding() { adding = false; chosen = null; refused = false; ring(); }
    /** Noms et numéros des PC acceptés. */
    synchronized List<String[]> known() {
        List<String[]> l = new ArrayList<>();
        for (JSONObject p : pcs.values()) l.add(new String[] {p.optString("id"), p.optString("name")});
        return l;
    }
    private boolean knows(String host) { for (JSONObject p : pcs.values()) if (host.equals(p.optString("host"))) return true; return false; }

    private void ring() { synchronized (bell) { bell.notifyAll(); } }
    private void pause(long ms) {
        if (ms <= 0) return;
        synchronized (bell) { if (!stop) try { bell.wait(ms); } catch (InterruptedException e) { stop = true; } }
    }

    static boolean isPrivate(String h) {
        if (h == null || !h.matches("\\d{1,3}(\\.\\d{1,3}){3}")) return false;
        String[] p = h.split("\\.");
        int[] n = new int[4];
        for (int i = 0; i < 4; i++) if ((n[i] = Integer.parseInt(p[i])) > 255) return false;
        return n[0] == 10 || n[0] == 192 && n[1] == 168 || n[0] == 172 && n[1] >= 16 && n[1] < 32 || n[0] == 127;
    }

    // ---------- Boucle ----------

    @Override public void run() {
        int fails = 0;
        while (!stop) {
            long start = System.nanoTime();
            long wait = 1000;
            try {
                JSONObject pc;
                boolean pairing;
                synchronized (this) {
                    if (current == null || !pcs.containsKey(current)) current = pcs.isEmpty() ? null : pcs.keySet().iterator().next();
                    pairing = adding || current == null;
                    pc = pairing ? null : pcs.get(current);
                }
                if (!env.wifi()) { fails = 0; show("nowifi", null); wait = 1500; }
                else if (pairing) { pair(); wait = 1500; }
                else try {
                    read(pc);
                    fails = 0;
                } catch (Refused e) { // oublié sur le PC : la clé ne sert plus
                    synchronized (this) { pcs.remove(pc.getString("id")); refused = true; store(); }
                    wait = 0;
                } catch (IOException e) {
                    if (++fails >= 2) { show("lost", pc.optString("name")); find(pc); }
                }
            } catch (JSONException | RuntimeException e) { wait = 2000; }
            pause(wait - (System.nanoTime() - start) / 1000000);
        }
    }

    private void read(JSONObject pc) throws IOException, JSONException {
        String base = "http://" + pc.getString("host") + ":" + PORT, key = pc.getString("key");
        HttpURLConnection c = request(base + "/data", key);
        String data = new String(body(c, MAX_DATA), StandardCharsets.UTF_8), push = c.getHeaderField("X-Update");
        if (stop) return;
        env.show("{\"s\":\"ok\",\"d\":" + new JSONObject(data) + "}");
        if (push != null && !push.equals(lastPush)) {
            lastPush = push;
            env.install(body(request(base + "/apk", key), MAX_APK)); // Android vérifie la signature et demande l'accord
        }
    }

    /** Le PC a peut-être changé d'adresse, ou un autre PC accepté est allumé. */
    private void find(JSONObject pc) throws JSONException {
        JSONObject other = null;
        for (JSONObject f : discover()) {
            JSONObject k = pcs.get(f.getString("id"));
            if (k == null) continue;
            k.put("host", f.getString("host")).put("name", f.getString("name"));
            if (k == pc) { store(); return; }
            other = k;
        }
        if (other != null) synchronized (this) { if (pc.getString("id").equals(current)) { current = other.getString("id"); store(); } }
    }

    private void pair() throws JSONException {
        if (refused) { show("refused", null); return; }
        List<JSONObject> found = new ArrayList<>();
        for (JSONObject f : discover()) if (!pcs.containsKey(f.getString("id"))) found.add(f);
        if (found.isEmpty()) { show(adding ? "searchother" : "search", null); return; }
        // Le PC dont le code vient d'être scanné accepte tout de suite.
        for (JSONObject f : found) if (ask(f, true)) return;
        JSONObject one = found.size() == 1 ? found.get(0) : null;
        for (JSONObject f : found) if (f.getString("id").equals(chosen)) one = f;
        if (one != null) { if (!ask(one, false) && !refused) show("wait", one.getString("name")); return; }
        JSONArray a = new JSONArray();
        for (JSONObject f : found) a.put(new JSONObject().put("id", f.getString("id")).put("name", f.getString("name")));
        env.show(new JSONObject().put("s", "choose").put("pcs", a).toString());
    }

    /** @return true si le PC a donné sa clé. */
    private boolean ask(JSONObject pc, boolean quiet) throws JSONException {
        try {
            HttpURLConnection c = env.open(new URL("http://" + pc.getString("host") + ":" + PORT + "/pair"));
            limits(c);
            c.setRequestMethod("POST");
            c.setDoOutput(true);
            byte[] b = new JSONObject().put("id", env.phoneId()).put("name", env.phoneName()).put("quiet", quiet).toString().getBytes(StandardCharsets.UTF_8);
            c.setFixedLengthStreamingMode(b.length);
            c.setRequestProperty("Content-Type", "application/json");
            c.getOutputStream().write(b);
            JSONObject r = new JSONObject(new String(body(c, 4096), StandardCharsets.UTF_8));
            String s = r.optString("s");
            if (s.equals("refused")) { refused = true; show("refused", null); }
            if (!s.equals("ok")) return false;
            synchronized (this) {
                current = pc.getString("id");
                pcs.put(current, new JSONObject().put("id", current).put("name", pc.getString("name")).put("host", pc.getString("host")).put("key", r.getString("key")));
                adding = false; chosen = hint = null;
                store();
            }
            return true;
        } catch (IOException e) { return false; }
    }

    private synchronized void store() {
        try { env.save(new JSONObject().put("current", current).put("pcs", new JSONArray((Collection<?>) pcs.values())).toString()); } catch (JSONException ignored) { }
    }

    private void show(String state, String pc) throws JSONException {
        if (!stop) env.show(new JSONObject().put("s", state).put("pc", pc).put("others", !pcs.isEmpty()).toString());
    }

    // ---------- Réseau ----------

    /** Demande à tout le réseau local s'il y a un PC, et attend les réponses un court instant. */
    private List<JSONObject> discover() {
        Map<String, JSONObject> found = new LinkedHashMap<>();
        try (DatagramSocket s = env.udp()) {
            s.setBroadcast(true);
            byte[] q = "DCC?1".getBytes(StandardCharsets.US_ASCII);
            List<InetAddress> to = new ArrayList<>(env.broadcasts());
            String h; synchronized (this) { h = hint; }
            if (h != null) to.add(InetAddress.getByName(h));
            for (JSONObject p : new ArrayList<>(pcs.values())) if (isPrivate(p.optString("host"))) to.add(InetAddress.getByName(p.optString("host")));
            for (InetAddress a : to) try { s.send(new DatagramPacket(q, q.length, a, PORT)); } catch (IOException ignored) { }
            long end = System.nanoTime() + 700000000L;
            byte[] buf = new byte[1024];
            for (long left; (left = (end - System.nanoTime()) / 1000000) > 0; ) {
                s.setSoTimeout((int) left);
                DatagramPacket p = new DatagramPacket(buf, buf.length);
                s.receive(p);
                try {
                    JSONObject o = new JSONObject(new String(buf, 0, p.getLength(), StandardCharsets.UTF_8));
                    String host = p.getAddress().getHostAddress();
                    if (o.optInt("dcc") == 1 && isPrivate(host)) found.put(o.getString("id"), new JSONObject().put("id", o.getString("id")).put("name", o.getString("name")).put("host", host));
                } catch (JSONException ignored) { }
            }
        } catch (SocketTimeoutException done) {
        } catch (IOException | RuntimeException ignored) { }
        return new ArrayList<>(found.values());
    }

    private static void limits(HttpURLConnection c) { c.setConnectTimeout(2000); c.setReadTimeout(4000); c.setInstanceFollowRedirects(false); c.setUseCaches(false); }

    private HttpURLConnection request(String url, String key) throws IOException {
        HttpURLConnection c = env.open(new URL(url));
        limits(c);
        c.setRequestProperty("Authorization", "Bearer " + key);
        c.setRequestProperty("X-App", env.appCode() + " " + env.appName());
        return c;
    }

    private static byte[] body(HttpURLConnection c, int max) throws IOException {
        int code = c.getResponseCode();
        if (code == 401) { c.disconnect(); throw new Refused(); }
        if (code != 200) { c.disconnect(); throw new IOException("HTTP " + code); }
        ByteArrayOutputStream o = new ByteArrayOutputStream();
        try (InputStream in = c.getInputStream()) {
            byte[] b = new byte[16384];
            for (int n; (n = in.read(b)) > 0; ) { o.write(b, 0, n); if (o.size() > max) throw new IOException("trop long"); }
        }
        return o.toByteArray();
    }
}
