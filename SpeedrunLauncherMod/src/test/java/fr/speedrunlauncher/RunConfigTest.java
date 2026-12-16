package fr.speedrunlauncher;

import java.io.IOException;
import java.util.Properties;

/** Tests purs sans Minecraft ni JUnit : lancés par la tâche Gradle verifyPureTests. */
public final class RunConfigTest {
    private static int passed;

    public static void main(String[] args) throws IOException {
        Properties legacy = new Properties();
        legacy.setProperty("seed", "3970080857894574269");
        legacy.setProperty("signal-port", "9999");
        legacy.setProperty("signal-token", "tok");
        RunConfig v1 = RunConfig.parse(legacy);
        check(v1.signalVersion() == 1, "v1 par défaut");
        check(v1.category().equals("any-set-seed"), "catégorie par défaut");
        check(v1.worldName().startsWith("Speedrun-"), "nom de monde généré");
        check(!v1.runId().isBlank(), "run-id généré");

        Properties v2props = new Properties();
        v2props.setProperty("seed", "123");
        v2props.setProperty("signal-port", "1234");
        v2props.setProperty("signal-token", "secret");
        v2props.setProperty("signal-version", "2");
        v2props.setProperty("run-id", "abc123");
        v2props.setProperty("category", "any-set-seed");
        v2props.setProperty("world-name", "Speedrun-abc123");
        RunConfig v2 = RunConfig.parse(v2props);
        check(v2.eventLine("start").equals(
                "event=start;run-id=abc123;category=any-set-seed;seed=123;world=Speedrun-abc123"),
                "ligne événement v2");
        check(!v2.eventLine("finish").contains("secret"), "token absent de la ligne événement");

        Properties badPort = new Properties();
        badPort.setProperty("seed", "123");
        badPort.setProperty("signal-port", "70000");
        badPort.setProperty("signal-token", "tok");
        check(throwsIo(() -> RunConfig.parse(badPort)), "port invalide refusé");

        Properties badSeed = new Properties();
        badSeed.setProperty("seed", "pas-un-nombre");
        badSeed.setProperty("signal-port", "9999");
        badSeed.setProperty("signal-token", "tok");
        check(throwsIo(() -> RunConfig.parse(badSeed)), "seed invalide refusée");

        Properties dangerousWorld = new Properties();
        dangerousWorld.setProperty("seed", "123");
        dangerousWorld.setProperty("signal-port", "9999");
        dangerousWorld.setProperty("signal-token", "tok");
        dangerousWorld.setProperty("world-name", "../evil");
        check(!RunConfig.parse(dangerousWorld).worldName().contains("/"), "nom de monde dangereux nettoyé");

        System.out.println(passed + " tests purs réussis.");
    }

    private static void check(boolean condition, String name) {
        if (!condition) {
            throw new AssertionError("Échec : " + name);
        }
        passed++;
        System.out.println("PASS " + name);
    }

    private interface IoAction {
        void run() throws IOException;
    }

    private static boolean throwsIo(IoAction action) {
        try {
            action.run();
            return false;
        } catch (IOException expected) {
            return true;
        }
    }
}
