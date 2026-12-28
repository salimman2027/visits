package net.premiumasp.visits;

import android.Manifest;
import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.net.Uri;
import android.os.Bundle;
import android.webkit.*;

public class MainActivity extends Activity {
    // غيّر الرابط لو الدومين اتغير (لازم HTTPS)
    static final String URL = "https://visits.premiumasp.net/#rep";
    WebView web;
    ValueCallback<Uri[]> chooser;

    // روابط intent: (واتساب بيزنس/عادي): نفتحها، ولو التطبيق مش موجود نروح للرابط البديل
    void openIntent(String u) {
        try {
            Intent i = Intent.parseUri(u, Intent.URI_INTENT_SCHEME);
            i.addCategory(Intent.CATEGORY_BROWSABLE); i.setComponent(null); i.setSelector(null);
            startActivity(i);
        } catch (Exception e) {
            try {
                String f = Intent.parseUri(u, Intent.URI_INTENT_SCHEME).getStringExtra("browser_fallback_url");
                if (f != null) startActivity(new Intent(Intent.ACTION_VIEW, Uri.parse(f)));
            } catch (Exception ignored) {}
        }
    }

    // اتصال: يفتح NQ Phone (sa.nq.phone) ويتصل بالرقم على طول، ولو مش متسطّب يفتح برنامج الاتصال العادي
    void dial(Uri tel) {
        try {
            Intent i = new Intent(Intent.ACTION_VIEW, tel).setPackage("sa.nq.phone");
            startActivity(i);
        } catch (Exception e) {
            try { startActivity(new Intent(Intent.ACTION_DIAL, tel)); } catch (Exception ignored) {}
        }
    }

    @Override protected void onCreate(Bundle b) {
        super.onCreate(b);
        java.util.ArrayList<String> need = new java.util.ArrayList<>(java.util.Arrays.asList(Manifest.permission.ACCESS_FINE_LOCATION, Manifest.permission.RECORD_AUDIO, Manifest.permission.CAMERA));
        if (android.os.Build.VERSION.SDK_INT >= 33) need.add(Manifest.permission.POST_NOTIFICATIONS);
        requestPermissions(need.toArray(new String[0]), 1);
        web = new WebView(this);
        setContentView(web);
        WebSettings s = web.getSettings();
        // خط الموبايل الكبير: نكبّر النص لحد 120% بس علشان التصميم ما يبوظش
        s.setTextZoom(Math.max(85, Math.min(120, Math.round(getResources().getConfiguration().fontScale * 100))));
        s.setJavaScriptEnabled(true);
        s.setDomStorageEnabled(true);
        s.setGeolocationEnabled(true);
        s.setMediaPlaybackRequiresUserGesture(false);
        s.setSupportMultipleWindows(false);
        s.setJavaScriptCanOpenWindowsAutomatically(true);
        // يشبه Chrome العادي (بعض الاستضافات بتقفل الاتصال لو شافت WebView)
        s.setUserAgentString(s.getUserAgentString().replace("; wv", "").replaceAll("Version/[0-9.]+ ", ""));
        web.setWebViewClient(new WebViewClient() {
            @Override public boolean shouldOverrideUrlLoading(WebView v, WebResourceRequest r) {
                if ("tel".equals(r.getUrl().getScheme())) { dial(r.getUrl()); return true; }
                if ("intent".equals(r.getUrl().getScheme())) { openIntent(r.getUrl().toString()); return true; }
                if ("openext".equals(r.getUrl().getScheme())) {
                    try { startActivity(new android.content.Intent(android.content.Intent.ACTION_VIEW, Uri.parse(URL))); } catch (Exception ignored) {}
                    return true;
                }
                String h = r.getUrl().getHost();
                if (h != null && !h.endsWith("premiumasp.net") && !h.endsWith("openstreetmap.org") && !h.endsWith("cloudflare.com")) {
                    try { startActivity(new android.content.Intent(android.content.Intent.ACTION_VIEW, r.getUrl())); } catch (Exception ignored) {}
                    return true;
                }
                return false;
            }
            @Override public void onReceivedHttpError(WebView v, WebResourceRequest r, WebResourceResponse e) {
                if (r.isForMainFrame() && e.getStatusCode() >= 500) showErr(v, "HTTP " + e.getStatusCode());
            }
            @Override public void onReceivedError(WebView v, WebResourceRequest r, WebResourceError e) {
                if (r.isForMainFrame()) showErr(v, e.getErrorCode() + " — " + e.getDescription());
            }
            private void showErr(WebView v, String d) {
                v.loadDataWithBaseURL(null, "<html dir='rtl'><body style='font-family:sans-serif;text-align:center;padding:40px'><h2>تعذّر الاتصال</h2><p>تأكد من الإنترنت وحاول مرة أخرى.</p><p><a href='" + URL + "' style='font-size:20px'>إعادة المحاولة</a></p><p><a href='openext://x' style='font-size:20px'>فتح في المتصفح</a></p><p dir='ltr' style='color:#888;font-size:13px'>" + d + "</p></body></html>", "text/html", "utf-8", null);
            }
        });
        web.setWebChromeClient(new WebChromeClient() {
            @Override public void onGeolocationPermissionsShowPrompt(String o, GeolocationPermissions.Callback cb) {
                cb.invoke(o, checkSelfPermission(Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED, false);
            }
            @Override public void onPermissionRequest(PermissionRequest r) { runOnUiThread(() -> r.grant(r.getResources())); }
            @Override public boolean onShowFileChooser(WebView v, ValueCallback<Uri[]> cb, FileChooserParams p) {
                if (chooser != null) chooser.onReceiveValue(null);
                chooser = cb;
                // زرار «صوّر» / «فيديو» (capture): يفتح الكاميرا على طول بدل الجاليري
                boolean img = false, vid = false;
                for (String t : p.getAcceptTypes()) { if (t == null) continue; if (t.startsWith("image")) img = true; if (t.startsWith("video")) vid = true; }
                if (p.isCaptureEnabled() && (img ^ vid)) {
                    camVideo = vid;
                    if (checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) { requestPermissions(new String[]{Manifest.permission.CAMERA}, 4); return true; }
                    if (openCamera()) return true;
                }
                try { startActivityForResult(p.createIntent(), 2); } catch (Exception e) { chooser = null; return false; }
                return true;
            }
        });
        web.addJavascriptInterface(new Object() {
            @JavascriptInterface public void start(String tok) {
                getSharedPreferences("fv", MODE_PRIVATE).edit().putString("tok", tok).apply();
                runOnUiThread(() -> startTrack());
            }
            @JavascriptInterface public void remind(String json) { Reminders.schedule(MainActivity.this, json); }
            // حفظ ملف (مرفق إيميل / مرفق عميل) في التنزيلات وفتحه
            @JavascriptInterface public void save(String name, String mime, String b64) { runOnUiThread(() -> saveFile(name, mime, b64)); }
            // مشاركة ملف (صورة التقرير / PDF / Excel) عبر قائمة المشاركة بتاعة أندرويد: واتساب، إيميل، سلاك…
            @JavascriptInterface public void share(String name, String mime, String b64, String text) { runOnUiThread(() -> shareFile(name, mime, b64, text)); }
            @JavascriptInterface public String version() { return "2.2"; }
            // إملاء صوتي (الـ WebView مش بيدعم التعرف على الكلام): نفتح خدمة جوجل ونرجّع النص للصفحة
            @JavascriptInterface public void listen() { runOnUiThread(() -> startVoice()); }
            // اللي اتشارك من واتساب/أي تطبيق: الصفحة بتسحبه أول ما تجهز
            @JavascriptInterface public String takeShare() { String j = pendingShare; pendingShare = null; return j == null ? "" : j; }
            @JavascriptInterface public void stop() {
                getSharedPreferences("fv", MODE_PRIVATE).edit().remove("tok").apply();
                stopService(new Intent(MainActivity.this, TrackService.class));
            }
        }, "FVNative");
        web.loadUrl(URL);
        handleShare(getIntent());
    }

    volatile String pendingShare;
    @Override protected void onNewIntent(Intent i) { super.onNewIntent(i); setIntent(i); handleShare(i); }

    void handleShare(Intent in) {
        if (in == null) return;
        String a = in.getAction();
        if (!Intent.ACTION_SEND.equals(a) && !Intent.ACTION_SEND_MULTIPLE.equals(a)) return;
        final Intent it = in;
        new Thread(() -> {
            try {
                org.json.JSONObject o = new org.json.JSONObject();
                CharSequence t = it.getCharSequenceExtra(Intent.EXTRA_TEXT);
                String sub = it.getStringExtra(Intent.EXTRA_SUBJECT);
                o.put("text", (sub != null && t == null ? sub : "") + (t == null ? "" : t.toString()));
                java.util.ArrayList<Uri> us = new java.util.ArrayList<>();
                if (Intent.ACTION_SEND_MULTIPLE.equals(it.getAction())) { java.util.ArrayList<Uri> l = it.getParcelableArrayListExtra(Intent.EXTRA_STREAM); if (l != null) us.addAll(l); }
                else { Uri u = it.getParcelableExtra(Intent.EXTRA_STREAM); if (u != null) us.add(u); }
                org.json.JSONArray fs = new org.json.JSONArray();
                for (Uri u : us) {
                    if (fs.length() >= 6) break;
                    try {
                        String name = "ملف";
                        try (android.database.Cursor c = getContentResolver().query(u, new String[]{android.provider.OpenableColumns.DISPLAY_NAME}, null, null, null)) { if (c != null && c.moveToFirst()) name = c.getString(0); } catch (Exception ignored) {}
                        String mime = getContentResolver().getType(u);
                        java.io.ByteArrayOutputStream bo = new java.io.ByteArrayOutputStream();
                        try (java.io.InputStream is = getContentResolver().openInputStream(u)) { byte[] b = new byte[65536]; int n; while ((n = is.read(b)) > 0) { bo.write(b, 0, n); if (bo.size() > 20 * 1048576) throw new Exception("big"); } }
                        org.json.JSONObject f = new org.json.JSONObject();
                        f.put("name", name); f.put("mime", mime == null ? "application/octet-stream" : mime);
                        f.put("b64", android.util.Base64.encodeToString(bo.toByteArray(), android.util.Base64.NO_WRAP));
                        fs.put(f);
                    } catch (Exception e) { runOnUiThread(() -> android.widget.Toast.makeText(this, "ملف كبير أوي أو مش متاح — اتساب", android.widget.Toast.LENGTH_SHORT).show()); }
                }
                o.put("files", fs);
                pendingShare = o.toString();
                runOnUiThread(() -> { if (web != null) web.evaluateJavascript("window.fvShareNow&&fvShareNow()", null); });
            } catch (Exception ignored) {}
        }).start();
    }

    void startVoice() {
        try {
            Intent i = new Intent(android.speech.RecognizerIntent.ACTION_RECOGNIZE_SPEECH);
            i.putExtra(android.speech.RecognizerIntent.EXTRA_LANGUAGE_MODEL, android.speech.RecognizerIntent.LANGUAGE_MODEL_FREE_FORM);
            i.putExtra(android.speech.RecognizerIntent.EXTRA_LANGUAGE, "ar-EG");
            i.putExtra(android.speech.RecognizerIntent.EXTRA_PROMPT, "اتكلم… والكلام هيتكتب");
            startActivityForResult(i, 7);
        } catch (Exception e) {
            android.widget.Toast.makeText(this, "خدمة التعرف على الصوت مش متاحة — نزّل تطبيق Google", android.widget.Toast.LENGTH_LONG).show();
            web.evaluateJavascript("window.fvVoice&&fvVoice('')", null);
        }
    }

    void shareFile(String name, String mime, String b64, String text) {
        try {
            byte[] data = android.util.Base64.decode(b64, android.util.Base64.DEFAULT);
            String safe = name == null ? "report.png" : name.replaceAll("[\\\\/:*?\"<>|]", "_");
            java.io.File d = ShareProvider.dir(this);
            java.io.File[] old = d.listFiles(); if (old != null) for (java.io.File o : old) if (System.currentTimeMillis() - o.lastModified() > 3600_000L) o.delete();
            java.io.File f = new java.io.File(d, safe);
            try (java.io.FileOutputStream o = new java.io.FileOutputStream(f)) { o.write(data); }
            Uri uri = Uri.parse("content://" + ShareProvider.AUTH + "/" + Uri.encode(safe));
            Intent i = new Intent(Intent.ACTION_SEND);
            i.setType(mime == null || mime.isEmpty() ? "application/octet-stream" : mime);
            i.putExtra(Intent.EXTRA_STREAM, uri);
            if (text != null && !text.isEmpty()) i.putExtra(Intent.EXTRA_TEXT, text);
            i.setClipData(android.content.ClipData.newRawUri(safe, uri));
            i.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
            startActivity(Intent.createChooser(i, "مشاركة التقرير"));
        } catch (Exception e) {
            android.widget.Toast.makeText(this, "تعذّرت المشاركة", android.widget.Toast.LENGTH_SHORT).show();
        }
    }

    void saveFile(String name, String mime, String b64) {
        try {
            byte[] data = android.util.Base64.decode(b64, android.util.Base64.DEFAULT);
            if (mime == null || mime.isEmpty()) mime = "application/octet-stream";
            Uri uri;
            if (android.os.Build.VERSION.SDK_INT >= 29) {
                android.content.ContentValues cv = new android.content.ContentValues();
                cv.put(android.provider.MediaStore.Downloads.DISPLAY_NAME, name);
                cv.put(android.provider.MediaStore.Downloads.MIME_TYPE, mime);
                uri = getContentResolver().insert(android.provider.MediaStore.Downloads.EXTERNAL_CONTENT_URI, cv);
                try (java.io.OutputStream o = getContentResolver().openOutputStream(uri)) { o.write(data); }
            } else {
                java.io.File f = new java.io.File(getExternalFilesDir(android.os.Environment.DIRECTORY_DOWNLOADS), name);
                try (java.io.FileOutputStream o = new java.io.FileOutputStream(f)) { o.write(data); }
                android.widget.Toast.makeText(this, "اتحفظ: " + f.getAbsolutePath(), android.widget.Toast.LENGTH_LONG).show();
                return;
            }
            android.widget.Toast.makeText(this, "اتحفظ في التنزيلات: " + name, android.widget.Toast.LENGTH_SHORT).show();
            try { startActivity(new Intent(Intent.ACTION_VIEW).setDataAndType(uri, mime).addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)); } catch (Exception ignored) {}
        } catch (Exception e) {
            android.widget.Toast.makeText(this, "تعذّر حفظ الملف", android.widget.Toast.LENGTH_SHORT).show();
        }
    }

    Uri camUri; boolean camVideo;
    boolean openCamera() {
        try {
            Intent i = new Intent(camVideo ? android.provider.MediaStore.ACTION_VIDEO_CAPTURE : android.provider.MediaStore.ACTION_IMAGE_CAPTURE);
            camUri = null;
            if (!camVideo && android.os.Build.VERSION.SDK_INT >= 29) {
                android.content.ContentValues cv = new android.content.ContentValues();
                cv.put(android.provider.MediaStore.Images.Media.DISPLAY_NAME, "visit_" + System.currentTimeMillis() + ".jpg");
                cv.put(android.provider.MediaStore.Images.Media.MIME_TYPE, "image/jpeg");
                cv.put(android.provider.MediaStore.Images.Media.RELATIVE_PATH, "Pictures/Visits");
                camUri = getContentResolver().insert(android.provider.MediaStore.Images.Media.EXTERNAL_CONTENT_URI, cv);
                i.putExtra(android.provider.MediaStore.EXTRA_OUTPUT, camUri);
                i.addFlags(Intent.FLAG_GRANT_WRITE_URI_PERMISSION | Intent.FLAG_GRANT_READ_URI_PERMISSION);
            }
            if (camVideo) i.putExtra(android.provider.MediaStore.EXTRA_VIDEO_QUALITY, 1);
            startActivityForResult(i, 5);
            return true;
        } catch (Exception e) { camUri = null; return false; }
    }

    boolean askedBg = false;
    void startTrack() {
        if (checkSelfPermission(Manifest.permission.ACCESS_FINE_LOCATION) != PackageManager.PERMISSION_GRANTED) return;
        if (android.os.Build.VERSION.SDK_INT >= 29 && !askedBg
                && checkSelfPermission(Manifest.permission.ACCESS_BACKGROUND_LOCATION) != PackageManager.PERMISSION_GRANTED) {
            askedBg = true;
            android.widget.Toast.makeText(this, "اختر «السماح طوال الوقت» للموقع عشان التتبع يشتغل والتطبيق مقفول", android.widget.Toast.LENGTH_LONG).show();
            requestPermissions(new String[]{Manifest.permission.ACCESS_BACKGROUND_LOCATION}, 3);
        }
        try { startForegroundService(new Intent(this, TrackService.class)); } catch (Exception ignored) {}
        try {
            android.os.PowerManager pm = (android.os.PowerManager) getSystemService(POWER_SERVICE);
            if (!pm.isIgnoringBatteryOptimizations(getPackageName())) {
                startActivity(new Intent(android.provider.Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.parse("package:" + getPackageName())));
            }
        } catch (Exception ignored) {}
    }

    @Override public void onRequestPermissionsResult(int req, String[] p, int[] r) {
        if (req == 1 && getSharedPreferences("fv", MODE_PRIVATE).contains("tok")) startTrack();
        if (req == 4 && chooser != null) {
            boolean ok = r.length > 0 && r[0] == PackageManager.PERMISSION_GRANTED;
            if (!ok || !openCamera()) {
                android.widget.Toast.makeText(this, "اسمح للتطبيق باستخدام الكاميرا من الإعدادات", android.widget.Toast.LENGTH_LONG).show();
                chooser.onReceiveValue(null); chooser = null;
            }
        }
    }

    @Override protected void onActivityResult(int req, int res, Intent d) {
        if (req == 7) {
            String t = "";
            if (res == RESULT_OK && d != null) { java.util.ArrayList<String> r = d.getStringArrayListExtra(android.speech.RecognizerIntent.EXTRA_RESULTS); if (r != null && !r.isEmpty()) t = r.get(0); }
            web.evaluateJavascript("window.fvVoice&&fvVoice(" + org.json.JSONObject.quote(t) + ")", null);
            return;
        }
        if (req == 5 && chooser != null) {
            Uri u = null;
            if (res == RESULT_OK) {
                if (camUri != null) u = camUri;
                else if (d != null && d.getData() != null) u = d.getData();
                else if (d != null && d.getExtras() != null && d.getExtras().get("data") instanceof android.graphics.Bitmap) {
                    // أجهزة قديمة: الكاميرا بترجع صورة صغيرة بس
                    try {
                        java.io.File f = new java.io.File(getCacheDir(), "cam_" + System.currentTimeMillis() + ".jpg");
                        try (java.io.FileOutputStream o = new java.io.FileOutputStream(f)) { ((android.graphics.Bitmap) d.getExtras().get("data")).compress(android.graphics.Bitmap.CompressFormat.JPEG, 92, o); }
                        u = Uri.fromFile(f);
                    } catch (Exception ignored) {}
                }
            } else if (camUri != null) { try { getContentResolver().delete(camUri, null, null); } catch (Exception ignored) {} }
            chooser.onReceiveValue(u == null ? null : new Uri[]{u});
            chooser = null; camUri = null;
            return;
        }
        if (req == 2 && chooser != null) {
            chooser.onReceiveValue(WebChromeClient.FileChooserParams.parseResult(res, d));
            chooser = null;
        }
    }

    @Override public void onBackPressed() { if (web.canGoBack()) web.goBack(); else super.onBackPressed(); }
}
