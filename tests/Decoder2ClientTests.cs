using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace PepperDash.Essentials.Plugins.Camera.Axis.Tests;

/// <summary>
/// Runs the real client against a stand-in for a D1110 on AXIS OS 12: decoder.cgi is 404, every request needs a digest login,
/// and what is stored (logins, media sources, sequences) is kept and checked the way the Axis documentation describes.
/// The getMediaSources answers match the ones a real D1110 on 12.11.77 gave. The rest is from the documentation
/// </summary>
public class Decoder2ClientTests
{
	private const string Left = "rtsp://192.0.2.11/axis-media/media.amp?resolution=1920x1080";
	private const string Right = "rtsp://192.0.2.12/axis-media/media.amp?resolution=1920x1080";

	private sealed class FakeDecoder2 : IDisposable
	{
		public readonly Dictionary<string, Dictionary<string, string>> Devices = new();
		public readonly Dictionary<int, JObject> Sources = new();
		public readonly Dictionary<int, JObject> Sequences = new();
		public readonly List<string> Calls = new();
		public int? Playing;
		public int PlayFailures;
		public bool RefusePosition;
		public readonly FakeHttpServer Server;

		public FakeDecoder2() => Server = new FakeHttpServer(Answer);

		private (int, string, string) Answer(RecordedRequest r)
		{
			if (string.IsNullOrEmpty(r.Authorization))
				return (401, "", "Digest realm=\"AXIS_TEST\", nonce=\"abc\", algorithm=MD5, qop=\"auth\"");

			if (r.Path.StartsWith("/axis-cgi/externalipdeviceinfo/")) return (200, External(r), null);
			if (!r.Path.StartsWith("/axis-cgi/decoder/")) return (404, "<html>Not Found</html>", null);

			var body = JObject.Parse(r.Body);
			var method = body.Value<string>("method");
			var p = body["params"] as JObject;
			Calls.Add(method);

			body.Value<string>("apiVersion").Should().Be("2.0");

			switch (r.Path.Split('/').Last() + " " + method)
			{
				case "mediasource.cgi getMediaSources":
					return Ok(method, new JObject { { "mediaSources", new JArray(Sources.Values) } });

				case "mediasource.cgi setMediaSources":
					foreach (var source in ((JArray)p["mediaSources"]).Cast<JObject>())
					{
						if (!Devices.ContainsKey(source["stream"].Value<string>("externalIPDeviceInfoId"))) return Error(method, 2104);
						Sources[source.Value<int>("mediaSourceId")] = source;
					}
					return Ok(method, new JObject { { "ids", new JArray(((JArray)p["mediaSources"]).Select(s => s["mediaSourceId"])) } });

				case "layout.cgi setSequence":
					var id = p.Value<int>("id");
					id.Should().BeInRange(0, 24);
					id.Should().NotBe(Playing ?? -1, "the sequence on screen must not be edited");
					foreach (var segment in p["views"].SelectMany(v => v["segments"]))
					{
						if (!Sources.ContainsKey(segment.Value<int>("mediaSourceId"))) return Error(method, 2104);
					}
					Sequences[id] = p;
					return Ok(method, new JObject { { "id", id } });

				case "player.cgi playSequence":
					if (PlayFailures-- > 0) return Error(method, 1100);
					if (!Sequences.ContainsKey(p.Value<int>("id"))) return Error(method, 2104);
					Playing = p.Value<int>("id");
					return Ok(method, new JObject());

				case "player.cgi stopSequence":
					Playing = null;
					return Ok(method, new JObject());

				case "player.cgi getCurrentPosition":
					return Playing == null || RefusePosition ? Error(method, 1100) : Ok(method, new JObject { { "sequenceId", Playing }, { "sequenceIndex", 0 } });

				default:
					return Error(method, 2102);
			}
		}

		private string External(RecordedRequest r)
		{
			var cgi = r.Path.Split('/').Last();
			var form = r.Body.Split('&').Select(f => f.Split('=')).ToDictionary(f => Uri.UnescapeDataString(f[0]), f => Uri.UnescapeDataString(f[1].Replace('+', ' ')));
			Calls.Add(cgi);

			r.Method.Should().Be("POST");
			r.Query.Should().BeEmpty("a login in the query string ends up in the decoder's access log");

			if (cgi == "create.cgi" && Devices.ContainsKey(form["id"]))
				return "<?xml version=\"1.0\"?><DeviceResponse SchemaVersion=\"2.1\"><GeneralError><ErrorCode>150</ErrorCode><Description>Device already exists</Description></GeneralError></DeviceResponse>";

			Devices[form["id"]] = form;
			return "<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\n<DeviceResponse SchemaVersion=\"2.1\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\n<GeneralSuccess />\n</DeviceResponse>";
		}

		private static (int, string, string) Ok(string method, JObject data) =>
			(200, new JObject { { "apiVersion", "2.0" }, { "method", method }, { "data", data } }.ToString(), null);

		private static (int, string, string) Error(string method, int code) =>
			(200, new JObject { { "apiVersion", "2.0" }, { "method", method }, { "error", new JObject { { "code", code }, { "message", "Internal error" } } } }.ToString(), null);

		public JToken Segments => Sequences[Playing!.Value]["views"]![0]!["segments"];
		public JObject SourceOnScreen(int pane) => Sources[Segments[pane]!.Value<int>("mediaSourceId")];
		public void Dispose() => Server.Dispose();
	}

	private static AxisD1110DecoderClient ClientFor(FakeDecoder2 decoder, List<string> log = null, string api = null) => new(new AxisD1110Config
	{
		Host = "127.0.0.1",
		Port = decoder.Server.Port,
		Username = "user",
		Password = "decoderpass",
		DecoderApi = api,
		RequestTimeoutMs = 3000
	}, "d1110-1", m => log?.Add(m));

	private static AxisD1110StreamConfig Stream(string url, string password = "camera&pass=1!") =>
		new() { Name = "Exam 1", Url = url, Username = "admin", Password = password };

	[Fact]
	public void ANewDecoderWithNothingOnScreen_IsOnline()
	{
		using var decoder = new FakeDecoder2();
		using var client = ClientFor(decoder);

		var result = client.GetViewConfiguration();

		result.Success.Should().BeTrue();
		result.ErrorCode.Should().Be(0);
		result.ConfigurationId.Should().BeNull();
		client.ApiInUse.Should().Be(2);
		decoder.Server.Requests.Should().NotContain(r => r.Path == "/axis-cgi/decoder.cgi");
	}

	[Fact]
	public void OneStream_IsFullScreen_WithTheCameraLoginStoredOnTheDecoder()
	{
		using var decoder = new FakeDecoder2();
		using var client = ClientFor(decoder);

		client.SetViewConfiguration(Stream(Left)).Success.Should().BeTrue();

		var device = decoder.Devices.Single().Value;
		device["address"].Should().Be("192.0.2.11");
		device["username"].Should().Be("admin");
		device["password"].Should().Be("camera&pass=1!");
		device["schemaversion"].Should().Be("2");

		var stream = decoder.SourceOnScreen(0)["stream"]!;
		stream.Value<string>("externalIPDeviceInfoId").Should().Be(device["id"]);
		stream.Value<string>("manufacturer").Should().Be("com.axis.camera");
		stream.Value<string>("externalIPDeviceStreamParameters").Should().Be("camera=1&resolution=1920x1080&videocodec=h264");

		decoder.Segments.Should().HaveCount(1);
		var pane = decoder.Segments[0]!["pane"]!;
		new[] { "left", "top", "right", "bottom" }.Select(e => pane.Value<double>(e)).Should().Equal(0, 0, 1, 1);
	}

	[Fact]
	public void TwoStreams_AreSideBySide()
	{
		using var decoder = new FakeDecoder2();
		using var client = ClientFor(decoder);

		client.SetViewConfiguration(new[] { Stream(Left), Stream(Right) }).Success.Should().BeTrue();

		decoder.Segments.Select(s => s["pane"]!.Value<double>("left")).Should().Equal(0, 0.5);
		decoder.Segments.Select(s => s["pane"]!.Value<double>("top")).Should().Equal(0.25, 0.25);
		decoder.SourceOnScreen(1)["stream"]!.Value<string>("externalIPDeviceInfoId").Should().Be("pepperdash-192-0-2-12");
	}

	[Fact]
	public void SwitchingBack_OnlySendsTheSequence_AndNeverEditsTheOneOnScreen()
	{
		using var decoder = new FakeDecoder2();
		using var client = ClientFor(decoder);
		client.GetViewConfiguration();
		client.SetViewConfiguration(Stream(Left));
		client.SetViewConfiguration(Stream(Right));
		decoder.Calls.Clear();

		client.SetViewConfiguration(Stream(Left)).Success.Should().BeTrue();

		decoder.Calls.Should().Equal("setSequence", "playSequence");
		decoder.Sources.Should().HaveCount(2);
		decoder.SourceOnScreen(0)["stream"]!.Value<string>("externalIPDeviceInfoId").Should().Be("pepperdash-192-0-2-11");
	}

	[Fact]
	public void AfterARestart_WhatIsStoredIsUsedAgain()
	{
		using var decoder = new FakeDecoder2();
		using (var first = ClientFor(decoder)) first.SetViewConfiguration(Stream(Left));

		using var second = ClientFor(decoder);
		second.GetViewConfiguration();
		second.SetViewConfiguration(Stream(Left, "newpass")).Success.Should().BeTrue();

		decoder.Sources.Should().HaveCount(1);
		decoder.Devices.Single().Value["password"].Should().Be("newpass");
	}

	[Fact]
	public void SourcesMadeBySomebodyElse_AreLeftAlone()
	{
		using var decoder = new FakeDecoder2();
		decoder.Sources[500] = JObject.Parse("{\"mediaSourceId\":500,\"description\":\"Lobby\",\"stream\":{}}");
		using var client = ClientFor(decoder);

		client.SetViewConfiguration(Stream(Left)).Success.Should().BeTrue();

		decoder.Sources[500].Value<string>("description").Should().Be("Lobby");
		decoder.Sources.Should().ContainKey(501);
	}

	[Fact]
	public void WhenTheDecoderWasReset_EverythingIsStoredAgain()
	{
		using var decoder = new FakeDecoder2();
		using var client = ClientFor(decoder);
		client.SetViewConfiguration(Stream(Left));
		decoder.Sources.Clear();
		decoder.Sequences.Clear();
		decoder.Devices.Clear();
		decoder.Playing = null;

		client.SetViewConfiguration(Stream(Left)).Success.Should().BeTrue();

		decoder.Devices.Should().HaveCount(1);
		decoder.Playing.Should().NotBeNull();
	}

	[Fact]
	public void NoStreams_StopsPlayback()
	{
		using var decoder = new FakeDecoder2();
		using var client = ClientFor(decoder);
		client.SetViewConfiguration(Stream(Left));

		client.SetViewConfiguration(new AxisD1110StreamConfig[0]).Success.Should().BeTrue();

		decoder.Playing.Should().BeNull();
	}

	[Fact]
	public void WhenPlayIsRefused_ItStopsAndTriesAgain()
	{
		using var decoder = new FakeDecoder2 { PlayFailures = 1 };
		using var client = ClientFor(decoder);

		client.SetViewConfiguration(Stream(Left)).Success.Should().BeTrue();

		decoder.Calls.TakeLast(3).Should().Equal("playSequence", "stopSequence", "playSequence");
	}

	[Fact]
	public void AFailure_SaysWhichStep()
	{
		using var decoder = new FakeDecoder2 { PlayFailures = 99 };
		using var client = ClientFor(decoder);

		var result = client.SetViewConfiguration(Stream(Left));

		result.Success.Should().BeFalse();
		result.ErrorCode.Should().Be(1100);
		result.ErrorMessage.Should().Be("playSequence: Internal error");
	}

	[Fact]
	public void PasswordsAreNeverLogged()
	{
		var log = new List<string>();
		using var decoder = new FakeDecoder2();
		using var client = ClientFor(decoder, log);

		client.SetViewConfiguration(Stream(Left, "camerasecret"));

		log.Should().NotBeEmpty();
		log.Should().NotContain(l => l.Contains("camerasecret") || l.Contains("decoderpass"));
	}

	[Fact]
	public void AnOlderDecoder_FallsBackToDecoderCgi()
	{
		using var decoder = new FakeHttpServer(r => r.Path == "/axis-cgi/decoder.cgi"
			? (200, "{\"data\":{\"configurationId\":\"9\"}}", null)
			: (404, "", null));
		using var client = new AxisD1110DecoderClient(new AxisD1110Config { Host = "127.0.0.1", Port = decoder.Port }, "d");

		client.GetViewConfiguration().ConfigurationId.Should().Be("9");
		client.ApiInUse.Should().Be(1);

		client.SetViewConfiguration(Stream(Left)).Success.Should().BeTrue();
		decoder.Requests.Count(r => r.Path != "/axis-cgi/decoder.cgi").Should().Be(1, "it only asks once");
	}

	[Fact]
	public void AWrongLogin_IsReported_AndDoesNotPickAnApi()
	{
		using var decoder = new FakeHttpServer(r => (401, "", "Digest realm=\"AXIS\", nonce=\"abc\", qop=\"auth\", algorithm=MD5"));
		using var client = new AxisD1110DecoderClient(new AxisD1110Config { Host = "127.0.0.1", Port = decoder.Port, Username = "a", Password = "b" }, "d");

		client.GetViewConfiguration().ErrorCode.Should().Be(401);
		client.ApiInUse.Should().Be(0);
	}

	[Fact]
	public void NeitherApi_SaysSo()
	{
		using var device = new FakeHttpServer(r => (404, "", null));
		using var client = new AxisD1110DecoderClient(new AxisD1110Config { Host = "127.0.0.1", Port = device.Port }, "d");

		client.GetViewConfiguration().ErrorMessage.Should().Contain("neither");
	}

	[Fact]
	public void ApiOne_NeverTriesDecoder2()
	{
		using var decoder = new FakeDecoder2();
		using var client = ClientFor(decoder, null, "1");

		client.GetViewConfiguration().ErrorCode.Should().Be(404);
		decoder.Calls.Should().BeEmpty();
	}

	[Fact]
	public void AnotherPathOrPort_IsPassedOnAsAUri_WithoutTheLogin()
	{
		using var decoder = new FakeDecoder2();
		using var client = ClientFor(decoder);

		client.SetViewConfiguration(new AxisD1110StreamConfig { Url = "rtsp://joe:secret@10.0.0.5:8554/live/1?x=2" }).Success.Should().BeTrue();

		var stream = decoder.SourceOnScreen(0)["stream"]!;
		stream.Value<string>("manufacturer").Should().Be("other");
		stream.Value<string>("videoUri").Should().Be("rtsp://10.0.0.5:8554/live/1?x=2");
		var device = decoder.Devices.Single().Value;
		device["password"].Should().Be("secret");
		device["port"].Should().Be("8554");
	}

	[Fact]
	public void TheAnswerARealD1110Gave_IsASuccess()
	{
		var result = AxisDecoder2Client.ParseResponse("{\n  \"apiVersion\": \"2.0\",\n  \"method\": \"getMediaSources\",\n  \"data\": {\n    \"mediaSources\": []\n  }\n}", out var data);

		result.Success.Should().BeTrue();
		data["mediaSources"].Should().BeEmpty();
	}
}
