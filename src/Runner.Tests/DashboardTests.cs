using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using LiveTests.Runner;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class DashboardTests
{
    [Test]
    public void PortIsParsedAndChecked()
    {
        Assert.That(Options.Parse([]).Port, Is.Null);
        Assert.That(Options.Parse(["--port", "8123"]).Port, Is.EqualTo(8123));
        Assert.Throws<SetupException>(() => Options.Parse(["--port", "0"]));
        Assert.Throws<SetupException>(() => Options.Parse(["--port", "70000"]));
        Assert.Throws<SetupException>(() => Options.Parse(["--port", "web"]));
    }

    [Test]
    public void PortVariableServesTheDashboardWhenPortIsNotGiven()
    {
        Assert.That(Options.Parse([]).DashboardPort(null), Is.Null);
        Assert.That(Options.Parse([]).DashboardPort(" "), Is.Null);
        Assert.That(Options.Parse([]).DashboardPort(" 8124 "), Is.EqualTo(8124));
        Assert.That(Options.Parse(["--port", "8123"]).DashboardPort("8124"), Is.EqualTo(8123));
        var e = Assert.Throws<SetupException>(() => Options.Parse([]).DashboardPort("web"));
        Assert.That(e!.Message, Does.Contain("LIVETESTS_PORT"));
    }

    [Test]
    public void TeeCopiesWholeLinesAndPassesTextThrough()
    {
        var status = new RunStatus();
        var inner = new StringWriter();
        var tee = new ConsoleTee(inner, status, "out");
        tee.Write("[1/2] A01 First ... ");
        Assert.That(status.Snapshot()["lines"]!.AsArray(), Is.Empty);
        tee.WriteLine("PASS 1.2s");
        tee.Write("two\r\nthree\n");

        Assert.That(inner.ToString(), Is.EqualTo("[1/2] A01 First ... PASS 1.2s" + Environment.NewLine + "two\r\nthree\n"));
        var lines = status.Snapshot()["lines"]!.AsArray();
        Assert.That(lines.Select(l => (string)l!["text"]!), Is.EqualTo(new[] { "[1/2] A01 First ... PASS 1.2s", "two", "three" }));
        Assert.That(status.Snapshot(afterLine: 2)["lines"]!.AsArray().Select(l => (string)l!["text"]!), Is.EqualTo(new[] { "three" }));
    }

    [Test]
    public void SnapshotShowsTheRunningCaseAndTheResult()
    {
        var status = new RunStatus();
        status.Describe("My Mod");
        status.AddSuite("default", "Every case");
        status.SetGame("game", "loading");
        status.SetGame("game", "ready", 52.34);
        List<CaseResult> cases = [new("A01", "First"), new("A02", "Second")];
        cases[0].Status = "PASS";
        Assert.That(status.Snapshot()["suites"]![0]!["cases"]!.AsArray(), Is.Empty);
        status.SetCases("default", cases);
        status.SetPhase("cases");
        status.CaseStarted(cases[1]);

        var snapshot = status.Snapshot();
        Assert.That((string)snapshot["phase"]!, Is.EqualTo("cases"));
        Assert.That((bool)snapshot["done"]!, Is.False);
        Assert.That((string)snapshot["games"]![0]!["state"]!, Is.EqualTo("ready"));
        Assert.That((double)snapshot["games"]![0]!["ready_seconds"]!, Is.EqualTo(52.3));
        var suite = snapshot["suites"]!.AsArray().Single()!;
        Assert.That((string)suite["name"]!, Is.EqualTo("default"));
        Assert.That((string)suite["description"]!, Is.EqualTo("Every case"));
        Assert.That(suite["cases"]!.AsArray().Select(c => (string)c!["status"]!), Is.EqualTo(new[] { "PASS", "RUNNING" }));

        cases[1].Status = "FAIL";
        cases[1].Detail = "No fresh snapshot event from game";
        status.CaseEnded();
        var report = new Report { Name = "My Mod", RunDir = "/results/1", Cases = cases, Environment = [], Evidence = [] };
        report.Error = "A02 failed: No fresh snapshot event from game";
        status.Finish(report, "/results/1/report.zip", null, ExitCodes.Fail);

        snapshot = status.Snapshot();
        Assert.That((bool)snapshot["done"]!, Is.True);
        Assert.That((string)snapshot["phase"]!, Is.EqualTo("done"));
        Assert.That((string)snapshot["result"]!["status"]!, Is.EqualTo("FAIL"));
        Assert.That((string)snapshot["result"]!["summary"]!, Is.EqualTo("1 passed, 1 failed"));
        Assert.That((int)snapshot["result"]!["exit_code"]!, Is.EqualTo(1));
        // A run that already has its result keeps it.
        Assert.That(status.Abort("ERROR", "late", ExitCodes.Fail), Is.EqualTo(ExitCodes.Fail));
        Assert.That((string)status.Snapshot()["result"]!["status"]!, Is.EqualTo("FAIL"));
    }

    [Test]
    public void AbortRecordsARunThatStoppedBeforeItsReport()
    {
        var status = new RunStatus();
        status.SetResultsDir("/results/2");
        Assert.That(status.Abort("SETUP ERROR", "The host game exited while loading.", ExitCodes.Setup), Is.EqualTo(ExitCodes.Setup));
        var result = status.Snapshot()["result"]!;
        Assert.That((string)result["status"]!, Is.EqualTo("SETUP ERROR"));
        Assert.That((string)result["error"]!, Is.EqualTo("The host game exited while loading."));
        Assert.That((string)result["results_dir"]!, Is.EqualTo("/results/2"));
    }

    [Test]
    public void DurationsReadAsSecondsThenMinutes()
    {
        Assert.That(ConsoleText.Duration(4.4), Is.EqualTo("4s"));
        Assert.That(ConsoleText.Duration(87), Is.EqualTo("1m 27s"));
        Assert.That(ConsoleText.Duration(600), Is.EqualTo("10m 00s"));
    }

    [Test]
    public async Task ServesThePageAndTheStatus()
    {
        var status = new RunStatus();
        status.Describe("My Mod");
        status.Print("out", "hello");
        var port = FreePort();
        var dashboard = Dashboard.Start(port, status);
        try
        {
            Assert.That(dashboard.Url, Is.EqualTo($"http://{(OperatingSystem.IsWindows() ? "localhost" : "127.0.0.1")}:{port}/"));
            using var http = new HttpClient();
            var page = await http.GetAsync(dashboard.Url);
            Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(page.Content.Headers.ContentType!.MediaType, Is.EqualTo("text/html"));
            Assert.That(await page.Content.ReadAsStringAsync(), Does.Contain("/api/status"));

            var json = JsonNode.Parse(await http.GetStringAsync(dashboard.Url + "api/status"))!;
            Assert.That((string)json["name"]!, Is.EqualTo("My Mod"));
            Assert.That((string)json["lines"]![0]!["text"]!, Is.EqualTo("hello"));
            json = JsonNode.Parse(await http.GetStringAsync(dashboard.Url + "api/status?after=1"))!;
            Assert.That(json["lines"]!.AsArray(), Is.Empty);

            Assert.That((await http.GetAsync(dashboard.Url + "nothing")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That((await http.PostAsync(dashboard.Url + "api/status", null)).StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));

            // A name that only resolves to this machine through someone else's DNS is not served.
            using var foreign = new HttpRequestMessage(HttpMethod.Get, dashboard.Url + "api/status");
            foreign.Headers.Host = "rebind.example:" + port;
            Assert.That(await IsServedAsync(http, foreign), Is.False);
        }
        finally
        {
            await dashboard.DisposeAsync();
        }
    }

    [Test]
    public async Task ARunnerThatRestartsOnTheSamePortIsANewRun()
    {
        var port = FreePort();
        using var http = new HttpClient();
        async Task<string> RunIdOf(RunStatus status)
        {
            var dashboard = Dashboard.Start(port, status);
            try
            {
                status.Abort("PASS", "done", 0);
                return (string)JsonNode.Parse(await http.GetStringAsync(dashboard.Url + "api/status"))!["run_id"]!;
            }
            finally
            {
                await dashboard.DisposeAsync();
            }
        }
        var first = await RunIdOf(new RunStatus());
        var second = await RunIdOf(new RunStatus());
        Assert.That(first, Is.Not.Empty);
        Assert.That(second, Is.Not.EqualTo(first));
    }

    [Test]
    public void HostOptionWinsOverTheVariable()
    {
        Assert.That(Options.Parse([]).DashboardHost(null), Is.Null);
        Assert.That(Options.Parse([]).DashboardHost(" "), Is.Null);
        Assert.That(Options.Parse([]).DashboardHost(" 10.0.0.4 "), Is.EqualTo(IPAddress.Parse("10.0.0.4")));
        Assert.That(Options.Parse(["--dashboard-host", "10.0.0.3"]).DashboardHost("10.0.0.4"), Is.EqualTo(IPAddress.Parse("10.0.0.3")));
    }

    [TestCase("*")]
    [TestCase("+")]
    [TestCase("0.0.0.0")]
    [TestCase("0.0.0.1")]
    [TestCase("224.0.0.1")]
    [TestCase("255.255.255.255")]
    [TestCase("10.1")]
    [TestCase("167772163")]
    [TestCase("010.0.0.3")]
    [TestCase("10.0.0.3:7373")]
    [TestCase("localhost")]
    [TestCase("::")]
    [TestCase("::1")]
    public void AHostThatIsNotOneIPv4AddressIsRefused(string value)
    {
        var option = Assert.Throws<SetupException>(() => Options.Parse(["--dashboard-host", value]));
        Assert.That(option!.Message, Does.Contain("--dashboard-host needs one IPv4 address").And.Contain("not " + value));
        var variable = Assert.Throws<SetupException>(() => Options.Parse([]).DashboardHost(value));
        Assert.That(variable!.Message, Does.Contain("LIVETESTS_HOST needs one IPv4 address").And.Contain("not " + value));
    }

    [Test]
    public void AHostWithoutAPortIsRefusedAsAnOptionAndIgnoredAsAVariable()
    {
        var output = new StringWriter();
        var e = Assert.Throws<SetupException>(() =>
            Program.StartDashboard(Options.Parse(["--dashboard-host", "10.0.0.3"]), null, null, new RunStatus(), output));
        Assert.That(e!.Message, Does.Contain("--port").And.Contain("LIVETESTS_PORT"));
        Assert.That(Program.StartDashboard(Options.Parse([]), null, "10.0.0.3", new RunStatus(), output), Is.Null);
        Assert.That(output.ToString(), Is.Empty);
    }

    [Test]
    public async Task ListensOnTheChosenAddressOnlyAndAnswersNoOtherHost()
    {
        var other = IPAddress.Parse("127.0.0.2");
        if (!HasAddress(other)) Assert.Ignore("This computer does not have 127.0.0.2; Linux and Windows do.");
        var port = FreePort();
        var output = new StringWriter();
        var options = Options.Parse(["--port", port.ToString(), "--dashboard-host", "127.0.0.2"]);
        Dashboard dashboard;
        try
        {
            dashboard = Program.StartDashboard(options, null, null, new RunStatus(), output)!;
        }
        catch (SetupException e) when (OperatingSystem.IsWindows() && e.Message.Contains("netsh"))
        {
            Assert.Ignore("Windows lets only an administrator listen on 127.0.0.2: " + e.Message);
            throw;
        }
        try
        {
            Assert.That(dashboard.Url, Is.EqualTo($"http://127.0.0.2:{port}/"));
            Assert.That(output.ToString(), Is.EqualTo($"Dashboard: http://127.0.0.2:{port}/{Environment.NewLine}"));
            using var http = new HttpClient();
            Assert.That((await http.GetAsync(dashboard.Url)).StatusCode, Is.EqualTo(HttpStatusCode.OK));

            using var elsewhere = new TcpClient();
            Assert.That(async () => await elsewhere.ConnectAsync(IPAddress.Loopback, port), Throws.InstanceOf<SocketException>());
            using var loopback = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/status");
            Assert.That(await IsServedAsync(http, loopback), Is.False);

            foreach (var host in new[] { "rebind.example", "127.0.0.1", "localhost" })
            {
                using var foreign = new HttpRequestMessage(HttpMethod.Get, dashboard.Url + "api/status");
                foreign.Headers.Host = $"{host}:{port}";
                // .NET's own listener refuses the name itself, before the dashboard's check; Windows' leaves it to the check.
                using var answer = await http.SendAsync(foreign);
                Assert.That(answer.StatusCode,
                    Is.EqualTo(OperatingSystem.IsWindows() ? HttpStatusCode.Forbidden : HttpStatusCode.NotFound), host);
            }
        }
        finally
        {
            await dashboard.DisposeAsync();
        }
    }

    [Test]
    public void TheCommandThatAllowsAnAddressNamesTheUserInsteadOfAShellsVariable()
    {
        var text = Dashboard.AllowAddress("http://10.0.0.3:7373/", @"PC\Some One");
        Assert.That(text, Does.EndWith("netsh http add urlacl url=http://10.0.0.3:7373/ user=\"PC\\Some One\""));
        Assert.That(text, Does.Not.Contain("%").And.Not.Contain("$"));
    }

    [Test]
    public void AMissingAddressIsAWarningThatNamesIt()
    {
        // Reserved for documentation (RFC 5737), so no computer has it.
        var output = new StringWriter();
        var options = Options.Parse(["--port", FreePort().ToString(), "--dashboard-host", "192.0.2.1"]);
        Assert.That(Program.StartDashboard(options, null, null, new RunStatus(), output), Is.Null);
        Assert.That(output.ToString(), Does.StartWith("Warning:").And.Contain("192.0.2.1").And.Not.Contain("Dashboard: http"));
    }

    [Test]
    public void APortInUseIsASetupError()
    {
        var port = FreePort();
        var first = Dashboard.Start(port, new RunStatus());
        try
        {
            Assert.Throws<SetupException>(() => Dashboard.Start(port, new RunStatus()));
        }
        finally
        {
            first.DisposeAsync().AsTask().Wait();
        }
    }

    // Windows' HTTP service refuses a name it does not serve itself: 400, then it closes the connection. Where a network
    // filter, such as an antivirus web shield, holds back a response that closes the connection, the 400 never arrives,
    // and the service resets the connection when its send times out, after 15 s. Either way the request is not served.
    private static async Task<bool> IsServedAsync(HttpClient http, HttpRequestMessage request)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            using var response = await http.SendAsync(request, timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    private static bool HasAddress(IPAddress address)
    {
        var listener = new TcpListener(address, 0);
        try
        {
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
