using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Gitberth.Data;
using Gitberth.Docker;
using Gitberth.Health;
using Gitberth.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// What NotificationTests left: Telegram's, Gotify's and Pushover's every refusal in words, a service that can't be reached
/// (its name unknown, nothing answering, a certificate, no answer in time) and a refusal whose answer isn't JSON; a mail
/// server refusing its recipients, cut off, untrusted or misused; a delivery cut short by its own timeout, by Gitberth
/// stopping, or by something nobody expected; the notices counted while they wait; and the container alerts' catches: an
/// event, a die and the crash summaries each failing on their own (the database gone), a die that isn't among the events,
/// and a Compose app's other service named as the app's.
/// </summary>
public sealed partial class NotificationTests
{
    // An HTTP client whose every request fails as the test says.
    private sealed class Failing(Func<HttpRequestMessage, Exception> fail) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw fail(request);
    }

    // A mail server that does what the test says, with the token it was given.
    private sealed class Acting(Func<CancellationToken, Task> act) : IMailer
    {
        public Task SendAsync(Destination destination, MailNotice mail, CancellationToken ct) => act(ct);
    }

    private static Destination Webhook => new() { Id = "w1", Kind = DestinationKind.Webhook, Name = "Hook", Url = "https://hooks.example.com/in" };

    [Fact]
    public void Telegram_gotify_and_pushover_refusals_say_each_code_their_way()
    {
        string Said(Destination channel, int code, string? why = null)
        {
            var refusal = NotificationSender.Refusal(channel, code, why);
            return $"{refusal.Message} [{(refusal.Transient ? "again" : "once")}]";
        }

        Assert.Equal("Telegram doesn't know that bot (404): check its token. [once]", Said(Telegram, 404));
        Assert.Equal("Telegram had a problem (502). It's tried again in a moment. [again]", Said(Telegram, 502));
        Assert.Equal("Telegram didn't take it (418): I'm a teapot. [once]", Said(Telegram, 418, "I'm a teapot"));
        Assert.Equal("Gotify says the address doesn't exist (404): check the server's address. [once]", Said(Gotify, 404));
        Assert.Equal("Gotify says too many messages were sent (429). It's tried again in a moment. [again]", Said(Gotify, 429));
        Assert.Equal("Gotify had a problem (503). It's tried again in a moment. [again]", Said(Gotify, 503));
        Assert.Equal("Gotify didn't take it (400): message is empty. [once]", Said(Gotify, 400, "message is empty"));
        Assert.Equal("Pushover refused it (401): user key is invalid. Check the API token and the user key. [once]", Said(Pushover, 401, "user key is invalid"));
        Assert.Equal("Pushover had a problem (500). It's tried again in a moment. [again]", Said(Pushover, 500));
    }

    [Fact]
    public async Task A_service_that_cant_be_reached_or_takes_too_long_is_said_in_words_and_tried_again()
    {
        async Task<NotifyException> FailsWith(Exception thrown, Destination? channel = null)
        {
            var sender = new NotificationSender(new Factory(new Failing(_ => thrown)), _mailer);
            return await Assert.ThrowsAsync<NotifyException>(() => sender.SendAsync(channel ?? Discord, Sample(), CancellationToken.None));
        }

        var slow = await FailsWith(new TaskCanceledException("The operation was canceled."), Webhook);
        Assert.Equal(("The webhook didn't answer in time.", true), (slow.Message, slow.Transient));
        Assert.Equal("Discord couldn't be reached: its name isn't known (DNS).",
            (await FailsWith(new HttpRequestException("No such host", new SocketException((int)SocketError.HostNotFound)))).Message);
        Assert.Equal("Discord couldn't be reached: nothing answers there.",
            (await FailsWith(new HttpRequestException("Refused", new SocketException((int)SocketError.ConnectionRefused)))).Message);
        Assert.Equal("Discord couldn't be reached: its TLS certificate isn't trusted.",
            (await FailsWith(new HttpRequestException("SSL", new AuthenticationException("The remote certificate is invalid.")))).Message);
        Assert.Equal("Discord couldn't be reached: The connection was reset by the peer.",
            (await FailsWith(new HttpRequestException("Error", new IOException("The connection was reset by the peer")))).Message);
        var bare = await FailsWith(new HttpRequestException("An error occurred while sending the request"));
        Assert.Equal(("Discord couldn't be reached: An error occurred while sending the request.", true), (bare.Message, bare.Transient));
    }

    [Fact]
    public async Task A_refusal_whose_answer_isnt_json_says_its_code_alone()
    {
        _endpoint.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("<html>Bad gateway</html>", Encoding.UTF8, "text/html") };
        var refused = await Assert.ThrowsAsync<NotifyException>(() => _sender.SendAsync(Telegram, Sample(), CancellationToken.None));
        Assert.Equal(("Telegram didn't take it (400).", false), (refused.Message, refused.Transient));
    }

    [Fact]
    public async Task A_mail_server_that_refuses_its_recipients_is_cut_off_or_untrusted_says_so()
    {
        async Task<NotifyException> MailFails(Exception thrown)
        {
            _mailer.Throw = thrown;
            return await Assert.ThrowsAsync<NotifyException>(() => _sender.SendAsync(Email, Sample(), CancellationToken.None));
        }

        Assert.Equal("The mail server refused me@example.com, ops@example.com.", (await MailFails(new SmtpFailedRecipientsException("Refused",
            [new SmtpFailedRecipientException(SmtpStatusCode.MailboxUnavailable, "me@example.com"), new SmtpFailedRecipientException(SmtpStatusCode.MailboxUnavailable, "ops@example.com")]))).Message);
        Assert.Equal("The mail server refused ops@example.com.", (await MailFails(new SmtpFailedRecipientException(SmtpStatusCode.MailboxUnavailable, "ops@example.com"))).Message);
        var cut = await MailFails(new SmtpException("Failure sending mail.", new IOException("Unable to read data from the transport connection")));
        Assert.Equal(("The mail server smtp.example.com couldn't be reached on port 587: Unable to read data from the transport connection.", true), (cut.Message, cut.Transient));
        Assert.Equal("The mail server's TLS certificate isn't trusted: The remote certificate is invalid according to the validation procedure.",
            (await MailFails(new AuthenticationException("The remote certificate is invalid according to the validation procedure."))).Message);
        Assert.Equal("The mail couldn't be sent: The SMTP host was not specified.", (await MailFails(new InvalidOperationException("The SMTP host was not specified."))).Message);
    }

    [Fact]
    public async Task A_delivery_cut_short_by_its_timeout_gitberth_stopping_or_the_unforeseen_is_kept_as_it_went()
    {
        var log = new LogLines<Notifier>();
        Notifier With(IMailer mailer) => new(_choices, new NotificationSender(new Factory(_endpoint), mailer), _settings, log) { RetryAfter = TimeSpan.Zero };

        // The send gave up on its own (its timeout, not Gitberth stopping): said as no answer in time.
        var timedOut = With(new Acting(_ => throw new OperationCanceledException()));
        await timedOut.DeliverAsync(Email, Sample(), CancellationToken.None);
        Assert.Equal((false, "Email didn't answer in time."), (timedOut.LastFor("m1")!.Ok, timedOut.LastFor("m1")!.Error));

        // Gitberth stopping while it sends: nothing is kept, nothing said.
        using var stopping = new CancellationTokenSource();
        var stopped = With(new Acting(ct =>
        {
            stopping.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }));
        await stopped.DeliverAsync(Email, Sample(), stopping.Token);
        Assert.Null(stopped.LastFor("m1"));

        // Something no catch foresaw: logged, and kept with its words.
        var broken = With(new Acting(_ => throw new FormatException("The mail's header isn't valid.")));
        await broken.DeliverAsync(Email, Sample(), CancellationToken.None);
        Assert.Equal((false, "The mail's header isn't valid."), (broken.LastFor("m1")!.Ok, broken.LastFor("m1")!.Error));
        Assert.Contains("Warning: Sending \"Deploy of web failed\" to Email failed | The mail's header isn't valid.", log.All);
    }

    [Fact]
    public async Task Notices_waiting_are_counted_until_each_has_gone_to_every_destination()
    {
        await _choices.SaveDestinationAsync(Discord);
        var notifier = new Notifier(_choices, _sender, _settings, NullLogger<Notifier>.Instance);
        Assert.Equal(0, notifier.Pending);
        Assert.True(notifier.Publish(Sample()));
        Assert.True(notifier.Publish(Sample() with { Title = "Deploy of web failed again" }));
        Assert.Equal(2, notifier.Pending);

        using var stop = new CancellationTokenSource();
        await notifier.StartAsync(stop.Token);
        try
        {
            await Eventually.UntilAsync(() => notifier.Pending == 0, "both notices sent");
            Assert.Equal(2, _endpoint.Calls.Count);
        }
        finally
        {
            await notifier.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void A_test_is_always_on_and_a_kind_settings_doesnt_offer_has_no_words_of_its_own()
    {
        Assert.True(_choices.IsOn(NotifyEvent.Test));
        Assert.Equal("e", Assert.Throws<ArgumentException>(() => NotificationSettings.When(NotifyEvent.Test)).ParamName);
        Assert.Empty(NotificationSettings.ParseMuted("[\"gb-web\""));
        // A destination whose address can't be read shows no address at all.
        Assert.Equal("", DestinationText.Target(Webhook with { Url = "not an address" }));
        // Telegram's icon says how it went.
        static string Text(NoticeLevel level) => System.Text.Json.Nodes.JsonNode.Parse(NotificationFormats.Telegram(Sample() with { Level = level }, "-100").Body)!["text"]!.GetValue<string>();
        Assert.StartsWith("✅ <b>", Text(NoticeLevel.Good));
        Assert.StartsWith("⚠️ <b>", Text(NoticeLevel.Warning));
    }

    // ---- The container alerts' catches ----

    private (ContainerAlerts Alerts, ContainerEventWatcher Watcher, LogLines<ContainerAlerts> Log) LoggedAlerts(TimeProvider clock)
    {
        var watcher = new ContainerEventWatcher(TestEngines.Home(api: new DockerApi("unix:///var/run/docker.sock", new HttpClientHandler())),
            new StatsStore(new GitberthOptions { DataDir = Path.GetTempPath() }), NullLogger<ContainerEventWatcher>.Instance);
        var log = new LogLines<ContainerAlerts>();
        var alerts = new ContainerAlerts(watcher, _notifier, _db, new GitberthOptions { DataDir = Path.GetTempPath(), OwnContainer = "gitberth" }, log, clock)
        {
            Settle = TimeSpan.Zero,
        };
        return (alerts, watcher, log);
    }

    private async Task LoseAppsAsync()
    {
        await using var db = _db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF; ALTER TABLE \"Apps\" RENAME TO \"AppsGone\";");
    }

    [Fact]
    public async Task A_die_that_isnt_among_the_events_is_left_and_one_that_cant_be_told_is_logged()
    {
        await _choices.SaveDestinationAsync(Discord);
        var (alerts, watcher, log) = LoggedAlerts(new Clock(T0.AddSeconds(30)));
        alerts.Since = T0.AddSeconds(-60);

        // Docker's events were forgotten (a restart of the stream) before the die was looked at: nothing to tell.
        await alerts.DiedAsync(E(10, "die", exit: 1, id: "never-heard"), default);
        Assert.Empty(Published());

        // A crash heard, with Gitberth's database gone: logged, never thrown at the event's reader.
        Hear(watcher, E(20, "start"), E(30, "die", exit: 1));
        await LoseAppsAsync();
        await alerts.DiedAsync(E(30, "die", exit: 1), default);
        Assert.Empty(Published());
        Assert.Contains(log.All, l => l.StartsWith("Warning: Couldn't tell about gb-web stopping", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_compose_apps_other_service_is_told_as_the_apps()
    {
        await _choices.SaveDestinationAsync(Discord);
        await using (var db = _db.CreateDbContext())
        {
            db.Apps.Add(new AppDefinition { Name = "Shop", Slug = "shop", Source = Apps.AppSource.Compose, CurrentImage = "" });
            await db.SaveChangesAsync();
        }
        var (alerts, _, _) = LoggedAlerts(new Clock(T0.AddSeconds(30)));
        alerts.Since = T0.AddSeconds(-60);

        await alerts.HealthAsync(E(10, "health_status: unhealthy", name: "gb-shop_worker", id: "w1"), default);

        var told = Assert.Single(Published());
        Assert.Equal(("Shop's worker service's health check is failing", "gb-shop"), (told.Title, told.Container));
    }

    [Fact]
    public async Task An_event_or_a_summary_that_fails_is_logged_and_the_alerts_go_on()
    {
        await _choices.SaveDestinationAsync(Discord);
        var clock = new HeldClock();
        var (alerts, watcher, log) = LoggedAlerts(clock);
        var at = clock.GetUtcNow().UtcDateTime;
        ContainerEvent Event(double seconds, string action, int? exit = null) => new(at.AddSeconds(seconds), "c1", "gb-web", action, exit, null, null);

        using var stop = new CancellationTokenSource();
        await alerts.StartAsync(stop.Token);
        try
        {
            // The summaries' minute timer is waiting.
            await clock.NextWaitAsync();
            // Two crashes in the window: told once, the second counted for the summary.
            foreach (var (start, die) in new[] { (1.0, 2.0), (3.0, 4.0) })
            {
                Hear(watcher, Event(start, "start"), Event(die, "die", 1));
                await alerts.DiedAsync(Event(die, "die", 1), default);
            }
            Assert.Single(Published());

            // Gitberth's database goes: a health event can't be told (the event loop logs it and goes on) ...
            await LoseAppsAsync();
            Assert.True(watcher.Heard(Event(5, "health_status: unhealthy"), clock.GetUtcNow().UtcDateTime));
            await Eventually.UntilAsync(() => log.Has("Couldn't tell about an event of gb-web"), "the failed event logged");

            // ... and neither can the summary at the end of the window.
            clock.Advance(ContainerAlerts.Window);
            await Eventually.UntilAsync(() => log.Has("Couldn't tell about repeated crashes"), "the failed summary logged");
            Assert.Empty(Published());
        }
        finally
        {
            stop.Cancel();
            await alerts.StopAsync(CancellationToken.None);
        }
    }
}
