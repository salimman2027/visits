/// الرابط الوحيد اللي لازم يتغيّر لو الدومين اتغيّر (لازم HTTPS).
const String kSiteHost = 'visits.premiumasp.net';
const String kHomeUrl = 'https://$kSiteHost/#rep';
const String kTrackUrl = 'https://$kSiteHost/api/track';

/// الدومينات اللي بتفتح جوه التطبيق؛ أي حاجة غيرها بتفتح برا (خرايط، واتساب، …).
const List<String> kInAppHosts = ['premiumasp.net', 'openstreetmap.org', 'cloudflare.com'];

bool isInAppHost(String? host) =>
    host != null && kInAppHosts.any((h) => host == h || host.endsWith('.$h'));
