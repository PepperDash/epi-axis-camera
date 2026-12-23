using FluentAssertions;
using Newtonsoft.Json;
using PepperDash.Essentials.Plugins.Camera.Axis;
using Xunit;

namespace PepperDash.Essentials.Plugins.Camera.Axis.Tests;

public class PreviewUrlCredentialsTests
{
	private const string Plain = "rtsp://192.168.10.240/axis-media/media.amp?resolution=800x450";

	private static string Build(string username, string password, bool hidden = false, string host = "192.168.10.240")
	{
		return AxisPrivacy.PreviewUrl(host, null, "800x450", hidden, username, password);
	}

	[Fact]
	public void TheFlagIsOffUnlessConfigured()
	{
		JsonConvert.DeserializeObject<AxisCameraConfig>("{}").PreviewUrlIncludesCredentials.Should().BeFalse();
		JsonConvert.DeserializeObject<AxisCameraConfig>("{\"previewUrlIncludesCredentials\": true}")
			.PreviewUrlIncludesCredentials.Should().BeTrue();
	}

	[Fact]
	public void TheLoginGoesBeforeTheHost()
	{
		Build("viewer", "secret").Should().Be("rtsp://viewer:secret@192.168.10.240/axis-media/media.amp?resolution=800x450");
	}

	[Fact]
	public void SpecialCharactersAreEncodedAndReadBack()
	{
		var url = Build("view er", "p@ss:w/r?d#%");

		url.Should().StartWith("rtsp://view%20er:p%40ss%3Aw%2Fr%3Fd%23%25@192.168.10.240/");

		AxisStreamUrl.TryParse(url, out var parsed).Should().BeTrue();
		parsed.Username.Should().Be("view er");
		parsed.Password.Should().Be("p@ss:w/r?d#%");
		parsed.ToUrl().Should().Be(Plain);
	}

	[Fact]
	public void NoUserNameMeansNoLogin()
	{
		Build("", "secret").Should().Be(Plain);
		Build(null, null).Should().Be(Plain);
	}

	[Fact]
	public void NoPasswordLeavesTheUserName()
	{
		Build("viewer", "").Should().StartWith("rtsp://viewer@192.168.10.240/");
	}

	[Fact]
	public void EmptyWithoutAnAddressOrDuringPrivacy()
	{
		Build("viewer", "secret", host: "").Should().BeEmpty();
		Build("viewer", "secret", hidden: true).Should().BeEmpty();
	}

	[Fact]
	public void ThePasswordIsMaskedForTheLog()
	{
		AxisHttpClient.MaskUrl(Build("viewer", "p@ss:word"))
			.Should().Be("rtsp://viewer:***@192.168.10.240/axis-media/media.amp?resolution=800x450");
	}
}
