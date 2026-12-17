namespace ChronoIsen.Server;

public static class SelfTest
{
    public static async Task<int> RunAsync()
    {
        var failures = 0;
        void Check(string name, bool condition)
        {
            Console.WriteLine($"{(condition ? "PASS" : "FAIL")} {name}");
            if (!condition) failures++;
        }

        var directory = Path.Combine(
            Path.GetTempPath(), "chrono-isen-self-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new ServerOptions
            {
                DataDirectory = directory,
                PublicBaseUrl = "https://chrono.example.fr",
                DiscordValidatorRoleIds = new HashSet<string> { "123" }
            };
            var store = new Store(options);
            var code = Security.NewParticipantCode();
            var participant = new Participant
            {
                Id = "participant_test",
                DisplayName = "Mathéo",
                DiscordUserId = "999",
                CodeHash = Security.HashParticipantCode(code)
            };
            await store.UpdateAsync(db => db.Participants.Add(participant));

            Check("code participant haché",
                participant.CodeHash != code &&
                participant.CodeHash == Security.HashParticipantCode(code));

            var submission = new Submission
            {
                Id = "sub_test",
                ParticipantId = participant.Id,
                ParticipantName = participant.DisplayName,
                ParticipantDiscordUserId = participant.DiscordUserId,
                UploadId = "upload_test",
                Status = "submitted",
                ValidationStatus = "validated",
                SizeBytes = 150_000,
                PartSizeBytes = 64 * 1024,
                Sha256 = new string('a', 64),
                SubmittedAt = DateTimeOffset.UtcNow,
                ValidatedAt = DateTimeOffset.UtcNow,
                Run = new RunMetadata
                {
                    Id = "run_test",
                    Username = "Matheo_83",
                    CategoryId = "any-set-seed",
                    CategoryName = "Any% Set Seed",
                    Seed = "3970080857894574269",
                    FinalTimeMilliseconds = 600_000,
                    Status = "Finished"
                }
            };
            Check("nombre de parties", submission.PartCount == 3);
            Check("dernière partie", submission.ExpectedPartSize(3) == 150_000 - 2 * 64 * 1024);

            var uploadToken = Security.UploadToken(store, submission, 2);
            Check("jeton upload valide",
                Security.VerifyUploadToken(store, uploadToken, submission.Id, submission.UploadId, 2));
            Check("jeton upload autre partie refusé",
                !Security.VerifyUploadToken(store, uploadToken, submission.Id, submission.UploadId, 3));
            Check("jeton upload altéré refusé",
                !Security.VerifyUploadToken(
                    store, uploadToken + "x", submission.Id, submission.UploadId, 2));

            var viewToken = Security.ViewToken(store, submission);
            Check("jeton visionnage valide", Security.VerifyViewToken(store, viewToken, submission));
            submission.ViewTokenVersion++;
            Check("ancien lien visionnage révoqué",
                !Security.VerifyViewToken(store, viewToken, submission));
            submission.ViewTokenVersion--;

            var slower = Clone(submission);
            slower.Id = "sub_slow";
            slower.Run.FinalTimeMilliseconds = 700_000;
            var pending = Clone(submission);
            pending.Id = "sub_pending";
            pending.ValidationStatus = "pending";
            pending.Run.FinalTimeMilliseconds = 500_000;
            var leaderboard = Leaderboard.Build(new[] { slower, submission, pending });
            Check("classement meilleur temps validé",
                leaderboard.Count == 1 &&
                leaderboard[0].SubmissionId == submission.Id &&
                leaderboard[0].FinalTimeMilliseconds == 600_000);
            Check("classement rendu avec mention Discord",
                Leaderboard.Render(new[] { submission }).Contains("<@999>"));
            Check("format temps", ChronoFormat.Time(600_123) == "10:00.123");
            Check("markdown échappé",
                ChronoFormat.EscapeMarkdown("a*b_c") == @"a\*b\_c");

            await store.UpdateAsync(db => db.Submissions.Add(submission));
            var reopened = new Store(options);
            var count = await reopened.ReadAsync(db => db.Submissions.Count);
            Check("base persistée", count == 1);
        }
        finally
        {
            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch
            {
                // Nettoyage best-effort.
            }
        }

        Console.WriteLine(failures == 0
            ? "Self-test Chrono ISEN Server : OK"
            : $"Self-test Chrono ISEN Server : {failures} échec(s)");
        return failures == 0 ? 0 : 1;
    }

    private static Submission Clone(Submission submission) =>
        System.Text.Json.JsonSerializer.Deserialize<Submission>(
            System.Text.Json.JsonSerializer.Serialize(submission))!;
}
