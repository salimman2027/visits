package net.premiumasp.visits;

import android.app.*;
import android.content.*;
import android.os.Build;

public class ReminderReceiver extends BroadcastReceiver {
    @Override public void onReceive(Context c, Intent i) {
        if (Intent.ACTION_BOOT_COMPLETED.equals(i.getAction())) {
            Reminders.schedule(c, c.getSharedPreferences("fv", Context.MODE_PRIVATE).getString("rem", "[]"));
            return;
        }
        NotificationManager nm = (NotificationManager) c.getSystemService(Context.NOTIFICATION_SERVICE);
        if (Build.VERSION.SDK_INT >= 26) nm.createNotificationChannel(new NotificationChannel("remind", "مواعيد المتابعة", NotificationManager.IMPORTANCE_HIGH));
        Notification.Builder nb = Build.VERSION.SDK_INT >= 26 ? new Notification.Builder(c, "remind") : new Notification.Builder(c);
        PendingIntent open = PendingIntent.getActivity(c, 0, new Intent(c, MainActivity.class), PendingIntent.FLAG_IMMUTABLE);
        nb.setContentTitle(i.getStringExtra("title")).setContentText(i.getStringExtra("text"))
          .setSmallIcon(android.R.drawable.ic_popup_reminder).setAutoCancel(true).setContentIntent(open);
        nm.notify(10000 + i.getIntExtra("id", 0), nb.build());
    }
}
