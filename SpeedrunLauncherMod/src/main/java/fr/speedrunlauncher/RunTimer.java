package fr.speedrunlauncher;

/**
 * Chronomètre de run intégré au mod (remplace l'affichage du datapack tiers,
 * dont les fonctions ne sont pas chargées sans Fabric API).
 *
 * Classe pure : le temps est injecté en nanosecondes monotones
 * ({@link System#nanoTime()} côté jeu) pour rester testable sans Minecraft.
 *
 * Cycle de vie : {@link #arm()} au clic « Lancer la run »,
 * {@link #startIfArmed(long)} à la première frame HUD dans le monde
 * (la génération du monde ne compte donc pas), {@link #reset()} au retour
 * à l'écran titre. Le temps est mural (RTA) : il continue pendant la pause.
 */
public final class RunTimer {
    private boolean armed;
    private boolean running;
    private long startNanos;

    /** Arme le chronomètre (clic « Lancer la run »), sans le démarrer. */
    public synchronized void arm() {
        armed = true;
        running = false;
        startNanos = 0L;
    }

    /** Démarre si armé (entrée dans le monde). Retourne vrai si ce tick l'a démarré. */
    public synchronized boolean startIfArmed(long nowNanos) {
        if (!armed || running) {
            return false;
        }
        running = true;
        startNanos = nowNanos;
        return true;
    }

    /** Arrête et réinitialise proprement (retour au menu titre / fin de run). */
    public synchronized void reset() {
        armed = false;
        running = false;
        startNanos = 0L;
    }

    /** Vrai entre le clic « Lancer la run » et le retour au menu titre. */
    public synchronized boolean isActive() {
        return armed;
    }

    public synchronized boolean isRunning() {
        return running;
    }

    public synchronized long elapsedNanos(long nowNanos) {
        if (!running) {
            return 0L;
        }
        return Math.max(0L, nowNanos - startNanos);
    }

    public long elapsedMillis(long nowNanos) {
        return elapsedNanos(nowNanos) / 1_000_000L;
    }

    public String formatted(long nowNanos) {
        return format(elapsedNanos(nowNanos));
    }

    /** Format HH:MM:SS (heures sur au moins 2 chiffres, sans plafond). */
    public static String format(long elapsedNanos) {
        long totalSeconds = Math.max(0L, elapsedNanos) / 1_000_000_000L;
        long hours = totalSeconds / 3600L;
        long minutes = (totalSeconds % 3600L) / 60L;
        long seconds = totalSeconds % 60L;
        return String.format("%02d:%02d:%02d", hours, minutes, seconds);
    }
}
