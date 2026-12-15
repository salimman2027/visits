import 'dart:io';

import 'package:android_intent_plus/android_intent.dart';
import 'package:url_launcher/url_launcher.dart';

import 'config.dart';

/// فتح الروابط اللي مش المفروض تفتح جوه الـ WebView (url_launcher + android_intent_plus).
class Links {
  Links._();

  static Future<void> external(Uri u) async {
    try {
      await launchUrl(u, mode: LaunchMode.externalApplication);
    } catch (_) {}
  }

  /// اتصال: على أندرويد بيفتح NQ Phone (sa.nq.phone)، ولو مش متسطّب يفتح برنامج الاتصال. على iOS الاتصال العادي.
  static Future<void> dial(Uri tel) async {
    if (Platform.isAndroid) {
      try {
        final i = AndroidIntent(action: 'action_view', data: tel.toString(), package: 'sa.nq.phone');
        if (await i.canResolveActivity() == true) return await i.launch();
      } catch (_) {}
    }
    await external(tel);
  }

  /// روابط intent:// (واتساب بيزنس/عادي على أندرويد). لو التطبيق مش موجود نفتح browser_fallback_url.
  static Future<void> intent(String u) async {
    if (Platform.isAndroid) {
      try {
        return await AndroidIntent.parseAndLaunch(u);
      } catch (_) {}
    }
    final m = RegExp(r'S\.browser_fallback_url=([^;]+)').firstMatch(u);
    if (m != null) await external(Uri.parse(Uri.decodeComponent(m.group(1)!)));
  }

  /// بيرجع true لو الرابط اتفتح برا الـ WebView (يعني نلغي تحميله جوه).
  static Future<bool> handle(Uri u, {required bool mainFrame}) async {
    switch (u.scheme) {
      case 'http':
      case 'https':
        if (!mainFrame || isInAppHost(u.host)) return false;
        await external(u);
        return true;
      case 'tel':
        await dial(u);
        return true;
      case 'intent':
        await intent(u.toString());
        return true;
      case 'openext':
        await external(Uri.parse(kHomeUrl));
        return true;
      case 'about':
      case 'data':
      case 'blob':
      case 'javascript':
        return false;
      default: // mailto, sms, whatsapp, geo, …
        await external(u);
        return true;
    }
  }
}
