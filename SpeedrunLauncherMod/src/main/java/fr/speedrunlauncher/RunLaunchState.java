package fr.speedrunlauncher;

import java.io.IOException;
import java.util.logging.Level;
import java.util.logging.Logger;

public final class RunLaunchState {
    private static final Logger LOGGER = Logger.getLogger("SpeedrunLauncher");
    private static final RunTimer TIMER = new RunTimer();
    private static RunRequest pendingRun;
    private static RunRequest activeRun;
    private static long lastTimerReportNanos;

    private RunLaunchState() {
    }

    public static boolean requestRun() {
        if (pendingRun != null) {
            return false;
        }
        try {
            RunRequest request = RunRequest.load();
            request.signalRunStarted();
            pendingRun = request;
            activeRun = request;
            lastTimerReportNanos = 0L;
            TIMER.arm();
            return true;
        } catch (IOException exception) {
            LOGGER.log(Level.SEVERE, "Impossible de démarrer la run configurée.", exception);
            return false;
        }
    }

    public static RunRequest pendingRun() {
        return pendingRun;
    }

    public static RunRequest consumeRun() {
        RunRequest request = pendingRun;
        pendingRun = null;
        return request;
    }

    /** Chronomètre HUD intégré, armé au clic et démarré à l'entrée dans le monde. */
    public static RunTimer timer() {
        return TIMER;
    }

    /** Vrai entre le clic « Lancer la run » et le retour au menu titre. */
    public static boolean isRunActive() {
        return TIMER.isActive();
    }

    /**
     * Rapporte le temps officiel du timer HUD au launcher, au plus une fois
     * par seconde. Ainsi, même si Minecraft est fermé directement, le
     * launcher conserve le dernier temps du timer en jeu.
     */
    public static void reportTimerIfDue(long nowNanos) {
        RunRequest request = activeRun;
        if (request == null || !TIMER.isRunning()) {
            return;
        }
        if (lastTimerReportNanos != 0L && nowNanos - lastTimerReportNanos < 1_000_000_000L) {
            return;
        }
        lastTimerReportNanos = nowNanos;
        long elapsedMillis = TIMER.elapsedMillis(nowNanos);
        Thread thread = new Thread(() -> {
            try {
                request.signal("timer", elapsedMillis);
            } catch (IOException exception) {
                LOGGER.log(Level.FINE, "Rapport du timer en jeu impossible.", exception);
            }
        }, "chrono-isen-timer-report");
        thread.setDaemon(true);
        thread.start();
    }

    /** Fin de run / retour au menu titre : temps final du timer puis reset. */
    public static void clearRun() {
        RunRequest request = activeRun;
        long elapsedMillis = TIMER.elapsedMillis(System.nanoTime());
        boolean wasRunning = TIMER.isRunning();
        pendingRun = null;
        activeRun = null;
        lastTimerReportNanos = 0L;
        TIMER.reset();
        if (request != null && wasRunning) {
            Thread thread = new Thread(() -> {
                try {
                    request.signal("stop", elapsedMillis);
                } catch (IOException exception) {
                    LOGGER.log(Level.FINE, "Signal de fin de run impossible.", exception);
                }
            }, "chrono-isen-run-stop");
            thread.setDaemon(true);
            thread.start();
        }
    }
}
