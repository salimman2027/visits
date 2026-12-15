import 'dart:collection';
import 'dart:convert';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_inappwebview/flutter_inappwebview.dart';
import 'package:package_info_plus/package_info_plus.dart';
import 'package:permission_handler/permission_handler.dart';

import 'config.dart';
import 'links.dart';
import 'reminders.dart';
import 'tracker.dart';

Future<void> main() async {
  WidgetsFlutterBinding.ensureInitialized();
  await Reminders.init();
  final info = await PackageInfo.fromPlatform();
  String? ua;
  if (Platform.isAndroid) {
    // يشبه Chrome العادي (بعض الاستضافات بتقفل الاتصال لو شافت WebView)
    try {
      ua = (await InAppWebViewController.getDefaultUserAgent())
          .replaceAll('; wv', '')
          .replaceAll(RegExp(r'Version/[0-9.]+ '), '');
    } catch (_) {}
    // نفس سلوك التطبيق القديم: نطلب الصلاحيات أول ما يفتح (الـ WebView على أندرويد محتاجها للكاميرا/المايك)
    await [Permission.locationWhenInUse, Permission.camera, Permission.microphone, Permission.notification]
        .request();
  }
  runApp(VisitsApp(version: info.version, userAgent: ua));
}

class VisitsApp extends StatelessWidget {
  const VisitsApp({super.key, required this.version, this.userAgent});
  final String version;
  final String? userAgent;

  @override
  Widget build(BuildContext context) => MaterialApp(
        title: 'الزيارات الميدانية',
        debugShowCheckedModeBanner: false,
        locale: const Locale('ar'),
        theme: ThemeData(colorSchemeSeed: const Color(0xFF1F4E8C), useMaterial3: true),
        home: WebShell(version: version, userAgent: userAgent),
      );
}

class WebShell extends StatefulWidget {
  const WebShell({super.key, required this.version, this.userAgent});
  final String version;
  final String? userAgent;

  @override
  State<WebShell> createState() => _WebShellState();
}

class _WebShellState extends State<WebShell> {
  InAppWebViewController? _web;

  /// الموقع بينادي window.FVNative.{start,stop,remind,version}؛ بنوصّلها بـ JS handlers
  /// الجاهزة في flutter_inappwebview (مفيش كود native).
  late final _bridge = UserScript(
    injectionTime: UserScriptInjectionTime.AT_DOCUMENT_START,
    source: '''
(function(){
  if (window.FVNative) return;
  var q = [];
  function call(n, a){
    var w = window.flutter_inappwebview;
    if (w && w.callHandler) w.callHandler(n, a); else q.push([n, a]);
  }
  window.addEventListener('flutterInAppWebViewPlatformReady', function(){
    var x; while ((x = q.shift())) window.flutter_inappwebview.callHandler(x[0], x[1]);
  });
  window.FVNative = {
    start: function(t){ call('fvStart', String(t || '')); },
    stop: function(){ call('fvStop', ''); },
    remind: function(j){ call('fvRemind', String(j || '[]')); },
    version: function(){ return "${widget.version}"; }
  };
})();''',
  );

  void _registerHandlers(InAppWebViewController c) {
    c.addJavaScriptHandler(
      handlerName: 'fvStart',
      callback: (a) => Tracker.instance.start(a.isEmpty ? '' : '${a.first}'),
    );
    c.addJavaScriptHandler(handlerName: 'fvStop', callback: (_) => Tracker.instance.stop());
    c.addJavaScriptHandler(
      handlerName: 'fvRemind',
      callback: (a) => Reminders.schedule(a.isEmpty ? '[]' : '${a.first}'),
    );
  }

  void _showError(InAppWebViewController c, String detail) {
    c.loadData(
      mimeType: 'text/html',
      encoding: 'utf-8',
      data: '''<html dir="rtl"><head><meta name="viewport" content="width=device-width,initial-scale=1"></head>
<body style="font-family:-apple-system,sans-serif;text-align:center;padding:40px">
<h2>تعذّر الاتصال</h2><p>تأكد من الإنترنت وحاول مرة أخرى.</p>
<p><a href="$kHomeUrl" style="font-size:20px">إعادة المحاولة</a></p>
<p><a href="openext://x" style="font-size:20px">فتح في المتصفح</a></p>
<p dir="ltr" style="color:#888;font-size:13px">${const HtmlEscape().convert(detail)}</p></body></html>''',
    );
  }

  @override
  Widget build(BuildContext context) {
    return PopScope(
      canPop: false,
      onPopInvokedWithResult: (didPop, _) async {
        if (didPop) return;
        final c = _web;
        if (c != null && await c.canGoBack()) {
          await c.goBack();
        } else {
          await SystemNavigator.pop();
        }
      },
      child: Scaffold(
        backgroundColor: Colors.white,
        body: SafeArea(
          child: InAppWebView(
            initialUrlRequest: URLRequest(url: WebUri(kHomeUrl)),
            initialUserScripts: UnmodifiableListView([_bridge]),
            initialSettings: InAppWebViewSettings(
              javaScriptEnabled: true,
              domStorageEnabled: true,
              geolocationEnabled: true,
              mediaPlaybackRequiresUserGesture: false,
              allowsInlineMediaPlayback: true,
              supportMultipleWindows: true,
              javaScriptCanOpenWindowsAutomatically: true,
              useShouldOverrideUrlLoading: true,
              userAgent: widget.userAgent,
              isInspectable: false,
            ),
            onWebViewCreated: (c) {
              _web = c;
              _registerHandlers(c);
            },
            shouldOverrideUrlLoading: (c, action) async {
              final u = action.request.url;
              if (u == null) return NavigationActionPolicy.ALLOW;
              final handled = await Links.handle(u, mainFrame: action.isForMainFrame);
              return handled ? NavigationActionPolicy.CANCEL : NavigationActionPolicy.ALLOW;
            },
            // window.open / target=_blank: نفس الدومين يفتح جوه، غيره برا
            onCreateWindow: (c, action) async {
              final u = action.request.url;
              if (u != null && !await Links.handle(u, mainFrame: true)) {
                await c.loadUrl(urlRequest: URLRequest(url: u));
              }
              return false;
            },
            onGeolocationPermissionsShowPrompt: (c, origin) async =>
                GeolocationPermissionShowPromptResponse(
              origin: origin,
              allow: await Permission.locationWhenInUse.isGranted,
              retain: false,
            ),
            onPermissionRequest: (c, r) async =>
                PermissionResponse(resources: r.resources, action: PermissionResponseAction.GRANT),
            onReceivedError: (c, req, err) {
              if (req.isForMainFrame != false && err.type != WebResourceErrorType.CANCELLED) {
                _showError(c, '${err.type} — ${err.description}');
              }
            },
            onReceivedHttpError: (c, req, res) {
              if (req.isForMainFrame != false && (res.statusCode ?? 0) >= 500) {
                _showError(c, 'HTTP ${res.statusCode}');
              }
            },
          ),
        ),
      ),
    );
  }
}
