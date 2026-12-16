package fr.speedrunlauncher;

import java.io.IOException;
import java.util.logging.Level;
import java.util.logging.Logger;

public final class RunLaunchState {
    private static final Logger LOGGER = Logger.getLogger("SpeedrunLauncher");
    private static final RunTimer TIMER = new RunTimer();
    private static RunRequest pendingRun;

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

    /** Fin de run / retour au menu titre : timer arrêté et réinitialisé. */
    public static void clearRun() {
        pendingRun = null;
        TIMER.reset();
    }
}
