using FluentAssertions;
using Newtonsoft.Json;
using PepperDash.Essentials.Plugins.Camera.Axis;
using Xunit;

namespace PepperDash.Essentials.Plugins.Camera.Axis.Tests;

public class PreviewUrlOptionsTests
{
	private const string Host = "192.168.10.250";
	private const string Base = "rtsp://192.168.10.250/axis-media/media.amp?";
	private const string Unchanged = Base + "resolution=800x450";

	private static AxisCameraConfig Config(string json) => JsonConvert.DeserializeObject<AxisCameraConfig>(json)!;

	private static string Url(string json, string path = null, bool hidden = false, string user = "viewer", string password = "secret")
	{
		var config = Config(json);
		return AxisPrivacy.PreviewUrl(config, AxisPreviewOptions.From(config), Host, path, hidden, user, password);
	}

	[Fact]
	public void NothingSetLeavesTheUrlAsBefore()
	{
		Url("{}").Should().Be(Unchanged);
		Url("{\"previewUrlIncludesCredentials\": true}")
			.Should().Be("rtsp://viewer:secret@192.168.10.250/axis-media/media.amp?resolution=800x450");
		AxisPreviewOptions.From(Config("{}")).Warnings.Should().BeEmpty();
	}

	[Theory]
	[InlineData("\"previewVideoCodec\": \"h264\"", "videocodec=h264")]
	[InlineData("\"previewVideoCodec\": \"H265\"", "videocodec=h265")]
	[InlineData("\"previewVideoCodec\": \"mjpeg\"", "videocodec=jpeg")]
	[InlineData("\"previewAudio\": true", "audio=1")]
	[InlineData("\"previewAudio\": false", "audio=0")]
	[InlineData("\"previewFps\": 15", "fps=15")]
	[InlineData("\"previewStreamProfile\": \"Quality\"", "streamprofile=Quality")]
	[InlineData("\"previewStreamProfile\": \"low & slow\"", "streamprofile=low%20%26%20slow")]
	[InlineData("\"previewCameraChannel\": 2", "camera=2")]
	public void EachPropertyAddsItsParameter(string property, string parameter)
	{
		Url("{" + property + "}").Should().Be(Unchanged + "&" + parameter);
	}

	[Fact]
	public void TheClientExample()
	{
		Url("{\"previewUrlIncludesCredentials\": true, \"previewVideoCodec\": \"h264\", \"previewAudio\": false}")
			.Should().Be("rtsp://viewer:secret@192.168.10.250/axis-media/media.amp?resolution=800x450&videocodec=h264&audio=0");
	}

	[Fact]
	public void APropertyReplacesTheSameParameterInTheStreamPath()
	{
		const string path = "/axis-media/media.amp?VideoCodec=h265&compression=30&videocodec=jpeg&audio=1";

		Url("{\"previewVideoCodec\": \"h264\", \"previewAudio\": false}", path)
			.Should().Be(Base + "videocodec=h264&compression=30&audio=0&resolution=800x450");
	}

	[Fact]
	public void TheStreamPathIsKeptForPropertiesNotSetOrNotValid()
	{
		const string path = "/axis-media/media.amp?videocodec=h265";

		Url("{}", path).Should().Be(Base + "videocodec=h265&resolution=800x450");
		Url("{\"previewVideoCodec\": \"vp9\"}", path).Should().Be(Base + "videocodec=h265&resolution=800x450");
	}

	[Theory]
	[InlineData("previewVideoCodec", "\"vp9\"")]
	[InlineData("previewVideoCodec", "264")]
	[InlineData("previewAudio", "\"off\"")]
	[InlineData("previewAudio", "0")]
	[InlineData("previewFps", "0")]
	[InlineData("previewFps", "-5")]
	[InlineData("previewFps", "1.5")]
	[InlineData("previewFps", "\"fast\"")]
	[InlineData("previewFps", "99999999999")]
	[InlineData("previewStreamProfile", "[\"a\"]")]
	[InlineData("previewCameraChannel", "0")]
	[InlineData("previewCameraChannel", "true")]
	public void AValueThatIsNotValidIsLeftOutWithAWarning(string property, string value)
	{
		var json = "{\"" + property + "\": " + value + "}";

		AxisPreviewOptions.From(Config(json)).Warnings.Should().ContainSingle().Which.Should().StartWith(property + " ");
		Url(json).Should().Be(Unchanged);
	}

	[Theory]
	[InlineData("null")]
	[InlineData("\"\"")]
	public void NullAndEmptyMeanNotSet(string value)
	{
		var config = Config("{\"previewVideoCodec\": " + value + "}");

		AxisPreviewOptions.From(config).Warnings.Should().BeEmpty();
	}

	[Fact]
	public void PrivacyStillClearsTheUrl()
	{
		Url("{\"previewVideoCodec\": \"h264\", \"previewUrlIncludesCredentials\": true}", hidden: true).Should().BeEmpty();
	}

	[Fact]
	public void SpecialCharactersInTheLoginSurviveWithTheOptionsAndAreMasked()
	{
		var url = Url("{\"previewUrlIncludesCredentials\": true, \"previewVideoCodec\": \"h264\"}", user: "view er", password: "p@ss:w/r?d# 1");

		url.Should().Be("rtsp://view%20er:p%40ss%3Aw%2Fr%3Fd%23%201@192.168.10.250/axis-media/media.amp?resolution=800x450&videocodec=h264");

		AxisStreamUrl.TryParse(url, out var parsed).Should().BeTrue();
		parsed.Username.Should().Be("view er");
		parsed.Password.Should().Be("p@ss:w/r?d# 1");
		parsed.Query.Should().Be("resolution=800x450&videocodec=h264");

		AxisHttpClient.MaskUrl(url)
			.Should().Be("rtsp://view%20er:***@192.168.10.250/axis-media/media.amp?resolution=800x450&videocodec=h264");
	}

	[Fact]
	public void ADecoderStreamNamingTheCameraIsNotChanged()
	{
		var camera = new Camera();
		var decoder = new AxisD1110Config { Resolution = "1920x1080" };
		var stream = new AxisD1110StreamConfig { CameraKey = camera.Key };

		AxisD1110StreamBuilder.TryBuild(decoder, stream, null, camera, out var result, out _).Should().BeTrue();

		result.Url.Should().Be("rtsp://192.168.10.250/axis-media/media.amp?resolution=1920x1080");
	}

	// the decoder sees a camera only through IAxisCameraSource, which carries no preview options
	private sealed class Camera : IAxisCameraSource
	{
		public string Key => "cam-01";
		public string Host => PreviewUrlOptionsTests.Host;
		public string Username => "viewer";
		public string Password => "secret";
		public string StreamPath => AxisStreamUrl.DefaultCameraPath;
		public bool PrivacyHidesVideo => false;
		public event EventHandler PrivacyChanged { add { } remove { } }
	}
}
