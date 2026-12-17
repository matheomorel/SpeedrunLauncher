package fr.speedrunlauncher;

import java.io.BufferedReader;
import java.io.IOException;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Properties;

public final class RunRequest {
    private final RunConfig config;

    private RunRequest(RunConfig config) {
        this.config = config;
    }

    public static RunRequest load() throws IOException {
        Path configFile = Path.of("config", "speedrunlauncher.properties");
        Properties properties = new Properties();
        try (InputStream input = Files.newInputStream(configFile)) {
            properties.load(input);
        }
        return new RunRequest(RunConfig.parse(properties));
    }

    public void signalRunStarted() throws IOException {
        signal("start");
    }

    /**
     * Signal local au launcher. v1 : token seul (démarrage).
     * v2 : token puis ligne d'événement start/finish/abandon/reset.
     * Le token n'est jamais journalisé.
     */
    public void signal(String event) throws IOException {
        signal(event, null);
    }

    public void signal(String event, Long elapsedMillis) throws IOException {
        try (Socket socket = new Socket()) {
            socket.connect(new InetSocketAddress(InetAddress.getByName("127.0.0.1"), config.signalPort()), 3000);
            socket.setSoTimeout(15000);
            String payload = config.signalToken() + "\n";
            if (config.signalVersion() >= 2) {
                payload += config.eventLine(event, elapsedMillis) + "\n";
            }
            socket.getOutputStream().write(payload.getBytes(StandardCharsets.UTF_8));
            socket.getOutputStream().flush();

            try (BufferedReader response = new BufferedReader(
                    new InputStreamReader(socket.getInputStream(), StandardCharsets.UTF_8))) {
                String result = response.readLine();
                if (result != null && result.length() > 512) {
                    result = result.substring(0, 512);
                }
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
        return config.seed();
    }

    public String worldName() {
        return config.worldName();
    }

    public RunConfig config() {
        return config;
    }
}
