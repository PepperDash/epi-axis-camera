using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace PepperDash.Essentials.Plugins.Camera.Axis
{
	/// <summary>
	/// The query parameters a camera's configuration adds to its preview URL. A property that is not set adds
	/// nothing. A value that is not valid adds nothing and is reported in <see cref="Warnings"/>
	/// </summary>
	public sealed class AxisPreviewOptions
	{
		private readonly List<KeyValuePair<string, string>> parameters = new List<KeyValuePair<string, string>>();
		private readonly List<string> warnings = new List<string>();

		/// <summary>
		/// One message per property with a value that is not valid, naming the property
		/// </summary>
		public IReadOnlyList<string> Warnings
		{
			get { return warnings; }
		}

		private AxisPreviewOptions()
		{
		}

		/// <summary>
		/// Reads the preview options of a camera
		/// </summary>
		/// <param name="config">Camera configuration</param>
		public static AxisPreviewOptions From(AxisCameraConfig config)
		{
			var options = new AxisPreviewOptions();

			options.Read("previewVideoCodec", "videocodec", config.PreviewVideoCodec, VideoCodec, "h264, h265 or mjpeg");
			options.Read("previewAudio", "audio", config.PreviewAudio, Audio, "true or false");
			options.Read("previewFps", "fps", config.PreviewFps, PositiveNumber, "a whole number above 0");
			options.Read("previewStreamProfile", "streamprofile", config.PreviewStreamProfile, StreamProfile, "the name of a stream profile");
			options.Read("previewCameraChannel", "camera", config.PreviewCameraChannel, PositiveNumber, "a whole number above 0");

			return options;
		}

		/// <summary>
		/// The URL with these parameters set. A parameter the URL already has is replaced
		/// </summary>
		/// <param name="url">Preview URL without the options</param>
		public AxisStreamUrl ApplyTo(AxisStreamUrl url)
		{
			foreach (var parameter in parameters)
			{
				url = url.WithParameter(parameter.Key, parameter.Value);
			}

			return url;
		}

		// convert returns null for a value that is not valid
		private void Read(string property, string parameter, JToken value, Func<JToken, string> convert, string expected)
		{
			if (value == null || value.Type == JTokenType.Null) return;
			if (value.Type == JTokenType.String && string.IsNullOrWhiteSpace((string)value)) return;

			var converted = convert(value);
			if (converted == null)
			{
				warnings.Add(property + " " + value.ToString(Newtonsoft.Json.Formatting.None) + " is not valid, expected " + expected + ". The preview URL is built without it");
				return;
			}

			parameters.Add(new KeyValuePair<string, string>(parameter, converted));
		}

		private static string VideoCodec(JToken value)
		{
			if (value.Type != JTokenType.String) return null;

			switch (((string)value).Trim().ToLowerInvariant())
			{
				case "h264": return "h264";
				case "h265": return "h265";
				// Axis asks for Motion JPEG as videocodec=jpeg
				case "mjpeg": return "jpeg";
				default: return null;
			}
		}

		private static string Audio(JToken value)
		{
			bool audio;
			if (value.Type == JTokenType.Boolean) audio = (bool)value;
			else if (value.Type != JTokenType.String || !bool.TryParse((string)value, out audio)) return null;

			return audio ? "1" : "0";
		}

		private static string PositiveNumber(JToken value)
		{
			if (value.Type != JTokenType.Integer && value.Type != JTokenType.String) return null;

			int number;
			return int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number) && number > 0
				? number.ToString(CultureInfo.InvariantCulture)
				: null;
		}

		private static string StreamProfile(JToken value)
		{
			return value.Type == JTokenType.String ? Uri.EscapeDataString(((string)value).Trim()) : null;
		}
	}
}
