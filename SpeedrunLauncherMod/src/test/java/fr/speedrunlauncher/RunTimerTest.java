package fr.speedrunlauncher;

/** Tests purs du chronomètre intégré (sans Minecraft ni JUnit). */
public final class RunTimerTest {
    private static int passed;

    public static void main(String[] args) {
        check(RunTimer.format(0L).equals("00:00:00"), "format zéro");
        check(RunTimer.format(999_999_999L).equals("00:00:00"), "format sous la seconde");
        check(RunTimer.format(61_000_000_000L).equals("00:01:01"), "format minutes/secondes");
        check(RunTimer.format(3_661_000_000_000L).equals("01:01:01"), "format heures");
        check(RunTimer.format(360_000_000_000_000L).equals("100:00:00"), "format heures > 99");
        check(RunTimer.format(-5_000_000_000L).equals("00:00:00"), "format négatif borné");

        RunTimer timer = new RunTimer();
        check(!timer.isActive() && !timer.isRunning(), "inactif au départ");
        check(!timer.startIfArmed(1_000L), "pas de démarrage sans armement");
        check(timer.formatted(9_000_000_000L).equals("00:00:00"), "zéro avant armement");

        timer.arm();
        check(timer.isActive() && !timer.isRunning(), "armé mais pas démarré");
        check(timer.formatted(9_000_000_000L).equals("00:00:00"), "zéro pendant la génération du monde");

        check(timer.startIfArmed(10_000_000_000L), "démarrage à l'entrée dans le monde");
        check(timer.isRunning(), "en cours après démarrage");
        check(!timer.startIfArmed(20_000_000_000L), "pas de redémarrage en cours de run");
        check(timer.formatted(10_000_000_000L).equals("00:00:00"), "zéro au démarrage");
        check(timer.formatted(10_000_000_000L + 65_500_000_000L).equals("00:01:05"), "temps écoulé");
        check(timer.formatted(5_000_000_000L).equals("00:00:00"), "horloge monotone incohérente bornée");

        timer.reset();
        check(!timer.isActive() && !timer.isRunning(), "reset arrête tout");
        check(timer.formatted(99_000_000_000L).equals("00:00:00"), "zéro après reset");
        check(!timer.startIfArmed(99_000_000_000L), "pas de démarrage après reset");

        timer.arm();
        check(timer.startIfArmed(100_000_000_000L), "réarmement pour la run suivante");
        check(timer.formatted(101_000_000_000L).equals("00:00:01"), "nouvelle run repart de zéro");

        System.out.println(passed + " tests timer réussis.");
    }

    private static void check(boolean condition, String name) {
        if (!condition) {
            throw new AssertionError("Échec : " + name);
        }
        passed++;
        System.out.println("PASS " + name);
    }
}
