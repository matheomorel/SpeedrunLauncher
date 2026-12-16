package fr.speedrunlauncher;

import java.io.IOException;
import java.io.BufferedReader;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Properties;
import java.util.UUID;

public final class RunRequest {
    private final String seed;
    private final int signalPort;
    private final String signalToken;
    private final String worldName;

    private RunRequest(String seed, int signalPort, String signalToken) {
        this.seed = seed;
        this.signalPort = signalPort;
        this.signalToken = signalToken;
        this.worldName = "Speedrun-" + UUID.randomUUID().toString().substring(0, 8);
    }

    public static RunRequest load() throws IOException {
        Path config = Path.of("config", "speedrunlauncher.properties");
        Properties properties = new Properties();
        try (InputStream input = Files.newInputStream(config)) {
            properties.load(input);
        }

        String seed = properties.getProperty("seed", "").trim();
        String token = properties.getProperty("signal-token", "").trim();
        int port;
        try {
            port = Integer.parseInt(properties.getProperty("signal-port", ""));
            Long.parseLong(seed);
        } catch (NumberFormatException exception) {
            throw new IOException("La seed ou le port du signal est invalide.", exception);
        }

        if (seed.isEmpty() || token.isEmpty() || port < 1 || port > 65535) {
            throw new IOException("La configuration de run est incomplète.");
        }

        return new RunRequest(seed, port, token);
    }

    public void signalRunStarted() throws IOException {
        try (Socket socket = new Socket()) {
            socket.connect(new InetSocketAddress(InetAddress.getByName("127.0.0.1"), signalPort), 3000);
            socket.setSoTimeout(15000);
            socket.getOutputStream().write((signalToken + "\n").getBytes(java.nio.charset.StandardCharsets.UTF_8));
            socket.getOutputStream().flush();

            try (BufferedReader response = new BufferedReader(
                    new InputStreamReader(socket.getInputStream(), java.nio.charset.StandardCharsets.UTF_8))) {
                String result = response.readLine();
                if (!"STARTED".equals(result)) {
                    String message = result != null && result.startsWith("ERROR ")
                            ? result.substring("ERROR ".length())
                            : "Le launcher n'a pas confirmé le démarrage de l'enregistrement.";
                    throw new IOException(message);
                }
            }
        }
    }

    public String seed() {
        return seed;
    }

    public String worldName() {
        return worldName;
    }
}
