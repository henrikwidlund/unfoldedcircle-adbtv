package uc.adbtv;

import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.util.List;

/**
 * Reads and controls the media session of an app when invoked with app_process. The shell has the permission for this,
 * but offers no command for the duration and for seeking.
 *
 * access                   prints "allowed" or "denied", depending on whether this Android version lets the shell do this
 * duration PACKAGE         prints the duration in milliseconds (0 if unknown) and the title, separated by a tab
 * seek PACKAGE POSITION    seeks to the position in milliseconds and prints "ok"
 *
 * Uses reflection like AppNames, so it can be compiled with a regular JDK without android.jar.
 */
public final class MediaSession {
    private MediaSession() {}

    public static void main(String[] args) {
        try {
            Class.forName("android.os.Looper").getMethod("prepareMainLooper").invoke(null);
            Class<?> activityThreadClass = Class.forName("android.app.ActivityThread");
            try {
                // Since Android 12 a process has to register the media services itself.
                activityThreadClass.getMethod("initializeMainlineModules").invoke(null);
            } catch (NoSuchMethodException ignored) {
                // older version
            }

            Object activityThread = activityThreadClass.getMethod("systemMain").invoke(null);
            Object context = activityThreadClass.getMethod("getSystemContext").invoke(activityThread);
            Object manager = Class.forName("android.content.Context").getMethod("getSystemService", String.class)
                    .invoke(context, "media_session");
            Method getActiveSessions = Class.forName("android.media.session.MediaSessionManager")
                    .getMethod("getActiveSessions", Class.forName("android.content.ComponentName"));
            if ("access".equals(args[0])) {
                printAccess(getActiveSessions, manager);
                System.exit(0);
            }

            Class<?> controllerClass = Class.forName("android.media.session.MediaController");
            for (Object controller : (List<?>) getActiveSessions.invoke(manager, (Object) null)) {
                if (!args[1].equals(controllerClass.getMethod("getPackageName").invoke(controller))) {
                    continue;
                }

                if ("seek".equals(args[0])) {
                    Object controls = controllerClass.getMethod("getTransportControls").invoke(controller);
                    Class.forName("android.media.session.MediaController$TransportControls").getMethod("seekTo", long.class)
                            .invoke(controls, Long.parseLong(args[2]));
                    // The call is asynchronous, don't exit before it is delivered.
                    Thread.sleep(150);
                    System.out.println("ok");
                } else {
                    Object metadata = controllerClass.getMethod("getMetadata").invoke(controller);
                    Class<?> metadataClass = Class.forName("android.media.MediaMetadata");
                    long duration = metadata == null ? 0
                            : (Long) metadataClass.getMethod("getLong", String.class).invoke(metadata, "android.media.metadata.DURATION");
                    Object title = metadata == null ? null
                            : metadataClass.getMethod("getText", String.class).invoke(metadata, "android.media.metadata.TITLE");
                    System.out.println(Math.max(0, duration) + "\t"
                            + (title == null ? "" : title.toString().replace('\t', ' ').replace('\r', ' ').replace('\n', ' ').trim()));
                }

                System.out.flush();
                break;
            }
        } catch (Throwable e) {
            System.err.println(e);
        }

        // Binder threads would keep the process alive.
        System.exit(0);
    }

    /** The permission is only checked here. Whoever gets the sessions may also read and control them. */
    private static void printAccess(Method getActiveSessions, Object manager) throws ReflectiveOperationException {
        try {
            getActiveSessions.invoke(manager, (Object) null);
            System.out.println("allowed");
        } catch (InvocationTargetException e) {
            // Anything else is no answer.
            if (!(e.getCause() instanceof SecurityException)) {
                throw e;
            }
            System.out.println("denied");
        }
        System.out.flush();
    }
}
