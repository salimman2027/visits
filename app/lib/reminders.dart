import 'dart:convert';
import 'dart:io';

import 'package:flutter_local_notifications/flutter_local_notifications.dart';
import 'package:shared_preferences/shared_preferences.dart';
import 'package:timezone/data/latest.dart' as tzdata;
import 'package:timezone/timezone.dart' as tz;

/// تذكيرات مواعيد المتابعة: بتتجدول محلياً على الموبايل وتشتغل حتى من غير نت.
/// الويب بيبعت JSON: [{id, t (epoch ms), title, text}]
class Reminders {
  Reminders._();
  static final _plugin = FlutterLocalNotificationsPlugin();
  static const _key = 'rem_ids';
  static bool _ready = false;
  static bool _asked = false;

  static const _details = NotificationDetails(
    android: AndroidNotificationDetails(
      'remind',
      'مواعيد المتابعة',
      importance: Importance.high,
      priority: Priority.high,
    ),
    iOS: DarwinNotificationDetails(presentAlert: true, presentSound: true, presentBanner: true),
  );

  static Future<void> init() async {
    if (_ready) return;
    tzdata.initializeTimeZones();
    await _plugin.initialize(
      settings: const InitializationSettings(
        android: AndroidInitializationSettings('@mipmap/ic_launcher'),
        iOS: DarwinInitializationSettings(
          requestAlertPermission: false,
          requestBadgePermission: false,
          requestSoundPermission: false,
        ),
      ),
    );
    _ready = true;
  }

  static Future<void> _askPermission() async {
    if (_asked) return;
    _asked = true;
    if (Platform.isIOS) {
      await _plugin
          .resolvePlatformSpecificImplementation<IOSFlutterLocalNotificationsPlugin>()
          ?.requestPermissions(alert: true, sound: true);
    } else {
      await _plugin
          .resolvePlatformSpecificImplementation<AndroidFlutterLocalNotificationsPlugin>()
          ?.requestNotificationsPermission();
    }
  }

  static Future<void> schedule(String json) async {
    await init();
    final sp = await SharedPreferences.getInstance();
    for (final id in sp.getStringList(_key) ?? const <String>[]) {
      final n = int.tryParse(id);
      if (n != null) await _plugin.cancel(id: n);
    }

    final now = DateTime.now().millisecondsSinceEpoch;
    final items = <Map<String, dynamic>>[];
    try {
      for (final o in jsonDecode(json) as List) {
        if (o is Map && o['t'] is num && (o['t'] as num) > now) items.add(o.cast<String, dynamic>());
      }
    } catch (_) {
      return;
    }
    items.sort((a, b) => (a['t'] as num).compareTo(b['t'] as num));
    // iOS بيسمح بـ 64 إشعار متجدول بس، فبناخد الأقرب
    final list = items.take(60).toList();
    if (list.isNotEmpty) await _askPermission();

    final ids = <String>[];
    for (final o in list) {
      final id = ((o['id'] as num?)?.toInt() ?? 0) & 0x7fffffff;
      try {
        await _plugin.zonedSchedule(
          id: id,
          title: '${o['title'] ?? ''}',
          body: '${o['text'] ?? ''}',
          scheduledDate: tz.TZDateTime.fromMillisecondsSinceEpoch(tz.UTC, (o['t'] as num).toInt()),
          notificationDetails: _details,
          androidScheduleMode: AndroidScheduleMode.inexactAllowWhileIdle,
        );
        ids.add('$id');
      } catch (_) {}
    }
    await sp.setStringList(_key, ids);
  }
}
