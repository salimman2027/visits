import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter/foundation.dart';
import 'package:geolocator/geolocator.dart';
import 'package:http/http.dart' as http;
import 'package:permission_handler/permission_handler.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'config.dart';

/// تتبع موقع المندوب في الخلفية وإرساله للسيرفر (POST /api/track).
/// أندرويد: Foreground Service بإشعار ثابت. iOS: Background location (المؤشر الأزرق).
class Tracker {
  Tracker._();
  static final Tracker instance = Tracker._();

  static const _tokKey = 'tok';
  StreamSubscription<Position>? _sub;
  DateTime? _lastSent;
  Position? _lastPos;
  bool _askedExtras = false;

  bool get running => _sub != null;

  Future<void> start(String token) async {
    final sp = await SharedPreferences.getInstance();
    await sp.setString(_tokKey, token);
    if (token.isEmpty || running) return;

    if (!await Geolocator.isLocationServiceEnabled()) return;
    var perm = await Geolocator.checkPermission();
    if (perm == LocationPermission.denied) perm = await Geolocator.requestPermission();
    if (perm == LocationPermission.denied || perm == LocationPermission.deniedForever) return;

    if (Platform.isAndroid && !_askedExtras) {
      _askedExtras = true;
      // «السماح طوال الوقت» + استثناء من توفير البطارية عشان التتبع ما يقفش
      try {
        if (!await Permission.locationAlways.isGranted) await Permission.locationAlways.request();
        if (!await Permission.ignoreBatteryOptimizations.isGranted) {
          await Permission.ignoreBatteryOptimizations.request();
        }
      } catch (_) {}
    }

    final LocationSettings settings = Platform.isAndroid
        ? AndroidSettings(
            accuracy: LocationAccuracy.high,
            distanceFilter: 0,
            intervalDuration: const Duration(seconds: 5),
            foregroundNotificationConfig: const ForegroundNotificationConfig(
              notificationTitle: 'الزيارات الميدانية',
              notificationText: 'التتبع شغال',
              notificationChannelName: 'التتبع',
              enableWakeLock: true,
              setOngoing: true,
            ),
          )
        : AppleSettings(
            accuracy: LocationAccuracy.high,
            distanceFilter: 5,
            activityType: ActivityType.otherNavigation,
            pauseLocationUpdatesAutomatically: false,
            allowBackgroundLocationUpdates: true,
            showBackgroundLocationIndicator: true,
          );

    _sub = Geolocator.getPositionStream(locationSettings: settings).listen(
      _onPosition,
      onError: (e) => debugPrint('track error: $e'),
    );
  }

  Future<void> stop() async {
    final sp = await SharedPreferences.getInstance();
    await sp.remove(_tokKey);
    await _sub?.cancel();
    _sub = null;
    _lastPos = null;
    _lastSent = null;
  }

  void _onPosition(Position p) {
    final now = DateTime.now();
    final last = _lastSent;
    final prev = _lastPos;
    if (last != null) {
      final ms = now.difference(last).inMilliseconds;
      if (ms < 5000) return;
      if (ms < 30000 && prev != null && _dist(prev, p) < 8) return;
    }
    double? speed;
    if (p.speed >= 0 && p.speedAccuracy >= 0 && p.speed > 0) {
      speed = p.speed * 3.6;
    } else if (prev != null && last != null) {
      final s = now.difference(last).inMilliseconds / 1000.0;
      if (s > 0) speed = _dist(prev, p) / s * 3.6;
    }
    _lastSent = now;
    _lastPos = p;
    _send({
      'lat': double.parse(p.latitude.toStringAsFixed(6)),
      'lng': double.parse(p.longitude.toStringAsFixed(6)),
      'acc': p.accuracy.roundToDouble(),
      if (speed != null) 'speed': double.parse(speed.toStringAsFixed(1)),
    });
  }

  double _dist(Position a, Position b) =>
      Geolocator.distanceBetween(a.latitude, a.longitude, b.latitude, b.longitude);

  Future<void> _send(Map<String, Object> body) async {
    final sp = await SharedPreferences.getInstance();
    final tok = sp.getString(_tokKey) ?? '';
    if (tok.isEmpty) return stop();
    try {
      final r = await http
          .post(
            Uri.parse(kTrackUrl),
            headers: {'Content-Type': 'application/json', 'Authorization': 'Bearer $tok'},
            body: jsonEncode(body),
          )
          .timeout(const Duration(seconds: 15));
      if (r.statusCode == 401) await stop();
    } catch (_) {
      // من غير نت: بنسيب النقطة (زي التطبيق القديم)
    }
  }
}
