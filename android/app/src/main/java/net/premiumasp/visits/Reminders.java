package net.premiumasp.visits;

import android.app.*;
import android.content.*;
import org.json.*;

/** تذكيرات مواعيد المتابعة: بتتجدول محلياً على الموبايل وتشتغل حتى من غير نت. */
public class Reminders {
    static void schedule(Context c, String json) {
        SharedPreferences sp = c.getSharedPreferences("fv", Context.MODE_PRIVATE);
        AlarmManager am = (AlarmManager) c.getSystemService(Context.ALARM_SERVICE);
        try {
            JSONArray old = new JSONArray(sp.getString("rem", "[]"));
            for (int i = 0; i < old.length(); i++) am.cancel(pi(c, old.getJSONObject(i)));
        } catch (Exception ignored) {}
        try {
            JSONArray a = new JSONArray(json);
            long now = System.currentTimeMillis();
            for (int i = 0; i < a.length(); i++) {
                JSONObject o = a.getJSONObject(i);
                long t = o.getLong("t");
                if (t <= now) continue;
                am.setAndAllowWhileIdle(AlarmManager.RTC_WAKEUP, t, pi(c, o));
            }
            sp.edit().putString("rem", json).apply();
        } catch (Exception ignored) {}
    }
    static PendingIntent pi(Context c, JSONObject o) {
        Intent i = new Intent(c, ReminderReceiver.class);
        i.putExtra("title", o.optString("title")).putExtra("text", o.optString("text")).putExtra("id", o.optInt("id"));
        return PendingIntent.getBroadcast(c, o.optInt("id"), i, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
    }
}
