package fr.speedrunlauncher;

import java.io.IOException;
import java.util.logging.Level;
import java.util.logging.Logger;

public final class RunLaunchState {
    private static final Logger LOGGER = Logger.getLogger("SpeedrunLauncher");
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
}
