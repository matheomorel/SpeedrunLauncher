package fr.speedrunlauncher;

import java.io.IOException;
import java.util.Properties;
import java.util.UUID;

/**
 * Configuration de run parsée depuis speedrunlauncher.properties.
 * Classe pure (aucune dépendance Minecraft/réseau) pour rester testable.
 * Rétrocompatible v1 : seed + signal-port + signal-token suffisent.
 */
public record RunConfig(
        String seed,
        int signalPort,
        String signalToken,
        int signalVersion,
        String runId,
        String category,
        String worldName) {

    public static RunConfig parse(Properties properties) throws IOException {
        String seed = clean(properties.getProperty("seed", ""));
        String token = clean(properties.getProperty("signal-token", ""));
        int port;
        int version;
        try {
            port = Integer.parseInt(clean(properties.getProperty("signal-port", "")));
            Long.parseLong(seed);
            version = Integer.parseInt(clean(properties.getProperty("signal-version", "1")));
        } catch (NumberFormatException exception) {
            throw new IOException("La seed, le port ou la version du signal est invalide.", exception);
        }
        if (seed.isEmpty() || token.isEmpty() || port < 1 || port > 65535 || (version != 1 && version != 2)) {
            throw new IOException("La configuration de run est incomplète.");
        }

        String runId = clean(properties.getProperty("run-id", ""));
        if (runId.isEmpty()) {
            runId = UUID.randomUUID().toString().replace("-", "");
        }
        String category = clean(properties.getProperty("category", "any-set-seed"));
        if (category.isEmpty()) {
            category = "any-set-seed";
        }
        String worldName = clean(properties.getProperty("world-name", ""));
        if (worldName.isEmpty() || worldName.contains("/") || worldName.contains("\\")) {
            worldName = "Speedrun-" + runId.substring(0, Math.min(8, runId.length()));
        }
        if (worldName.length() > 64) {
            worldName = worldName.substring(0, 64);
        }
        return new RunConfig(seed, port, token, version, runId, category, worldName);
    }

    /** Ligne d'événement du protocole v2 (jamais le token). */
    public String eventLine(String event) {
        return eventLine(event, null);
    }

    public String eventLine(String event, Long elapsedMillis) {
        String line = "event=" + clean(event)
                + ";run-id=" + clean(runId)
                + ";category=" + clean(category)
                + ";seed=" + clean(seed)
                + ";world=" + clean(worldName);
        if (elapsedMillis != null && elapsedMillis >= 0) {
            line += ";elapsed-ms=" + elapsedMillis;
        }
        return line;
    }

    private static String clean(String value) {
        return value == null ? "" : value.replace("\r", "").replace("\n", "").replace(";", "").trim();
    }
}
