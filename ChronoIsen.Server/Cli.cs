namespace ChronoIsen.Server;

public static class Cli
{
    public static async Task<int> RunAsync(string[] args, ServerOptions options)
    {
        if (args[0] == "self-test")
            return await SelfTest.RunAsync();
        if (args[0] != "participant" || args.Length < 2)
        {
            PrintHelp();
            return 2;
        }

        var store = new Store(options);
        switch (args[1])
        {
            case "add":
                return await AddParticipantAsync(args, store);
            case "list":
                return await ListParticipantsAsync(store);
            case "revoke":
                return await RevokeParticipantAsync(args, store);
            default:
                PrintHelp();
                return 2;
        }
    }

    private static async Task<int> AddParticipantAsync(string[] args, Store store)
    {
        if (args.Length < 3 || string.IsNullOrWhiteSpace(args[2]))
        {
            Console.Error.WriteLine("Usage : participant add \"Nom du participant\" [--discord-id 123456789]");
            return 2;
        }

        string? discordId = null;
        for (var i = 3; i < args.Length; i++)
        {
            if (args[i] == "--discord-id" && i + 1 < args.Length)
                discordId = args[++i];
        }
        if (discordId is not null && !discordId.All(char.IsDigit))
        {
            Console.Error.WriteLine("L'identifiant Discord doit contenir uniquement des chiffres.");
            return 2;
        }

        var code = Security.NewParticipantCode();
        var participant = new Participant
        {
            Id = Security.NewId("participant"),
            DisplayName = args[2].Trim(),
            DiscordUserId = discordId,
            CodeHash = Security.HashParticipantCode(code),
            CreatedAt = DateTimeOffset.UtcNow
        };
        await store.UpdateAsync(db => db.Participants.Add(participant));

        Console.WriteLine($"Participant créé : {participant.DisplayName}");
        Console.WriteLine($"ID : {participant.Id}");
        Console.WriteLine($"Code participant (à transmettre une seule fois) : {code}");
        Console.WriteLine("Le serveur ne conserve que l'empreinte du code.");
        return 0;
    }

    private static async Task<int> ListParticipantsAsync(Store store)
    {
        var participants = await store.ReadAsync(db => db.Participants
            .OrderBy(p => p.DisplayName)
            .Select(p => new
            {
                p.Id,
                p.DisplayName,
                p.DiscordUserId,
                p.Revoked,
                p.CreatedAt
            })
            .ToList());
        if (participants.Count == 0)
        {
            Console.WriteLine("Aucun participant.");
            return 0;
        }
        foreach (var participant in participants)
        {
            Console.WriteLine(
                $"{participant.Id} · {participant.DisplayName} · " +
                $"Discord {participant.DiscordUserId ?? "—"} · " +
                $"{(participant.Revoked ? "révoqué" : "actif")}");
        }
        return 0;
    }

    private static async Task<int> RevokeParticipantAsync(string[] args, Store store)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage : participant revoke <id-ou-nom>");
            return 2;
        }
        var query = string.Join(' ', args.Skip(2)).Trim();
        var revoked = await store.UpdateAsync(db =>
        {
            var participant = db.Participants.FirstOrDefault(p =>
                p.Id == query ||
                p.DisplayName.Equals(query, StringComparison.OrdinalIgnoreCase));
            if (participant is null)
                return false;
            participant.Revoked = true;
            participant.RevokedAt = DateTimeOffset.UtcNow;
            return true;
        });
        Console.WriteLine(revoked
            ? "Participant révoqué."
            : "Participant introuvable.");
        return revoked ? 0 : 1;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("Chrono ISEN Server");
        Console.WriteLine("  participant add \"Nom\" [--discord-id 123456789]");
        Console.WriteLine("  participant list");
        Console.WriteLine("  participant revoke <id-ou-nom>");
        Console.WriteLine("  self-test");
        Console.WriteLine("Sans argument : démarrer l'API et le bot Discord.");
    }
}
