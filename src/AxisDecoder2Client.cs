using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace PepperDash.Essentials.Plugins.Camera.Axis
{
	/// <summary>
	/// Client for the Axis VAPIX Decoder 2 API (/axis-cgi/decoder/*.cgi), which replaces decoder.cgi on AXIS OS 12.2 and later.
	/// <para>
	/// Decoder 2 does not take a camera URL and login when it is told what to show. The decoder stores three things and refers to
	/// them by id: the camera's address and login (External IP Device Information API), a media source (which camera, which stream
	/// settings) and a sequence (which media source in which pane). This client creates them the first time a stream is shown and
	/// remembers them, so the next time only the sequence is sent.
	/// </para>
	/// Not thread safe. The device sends every command through one queue
	/// </summary>
	public sealed class AxisDecoder2Client
	{
		private const string ApiVersion = "2.0";
		private const string MediaSourcePath = "/axis-cgi/decoder/mediasource.cgi";
		private const string LayoutPath = "/axis-cgi/decoder/layout.cgi";
		private const string PlayerPath = "/axis-cgi/decoder/player.cgi";
		private const string CapabilitiesPath = "/axis-cgi/decoder/decodercapabilities.cgi";
		private const string ExternalDevicePath = "/axis-cgi/externalipdeviceinfo/";

		private const int DeviceAlreadyExistsCode = 150;

		// media source ids are 0 to 999. Starting high stays clear of sources somebody makes by hand
		private const int FirstMediaSourceId = 500;
		private const int LastMediaSourceId = 999;

		/// <summary>
		/// Marks what this plugin stored on the decoder
		/// </summary>
		public const string OwnedPrefix = "PepperDash";

		/// <summary>
		/// The two sequences this plugin uses (ids are 0 to 24). It writes the one that is not playing and then plays it,
		/// so the picture on screen is never edited while it is up
		/// </summary>
		public static readonly int[] SequenceIds = { 23, 24 };

		private readonly AxisHttpClient http;
		private readonly string context;

		// logins stored on the decoder by this client, by external device id. The value tells whether the login changed since
		private readonly Dictionary<string, string> storedLogins = new Dictionary<string, string>();

		// media source id by what the source is. Null until it has been read from the decoder
		private Dictionary<string, int> ownedSources;
		private HashSet<int> usedSourceIds;

		private int playingSequence = -1;

		/// <summary>
		/// Constructor
		/// </summary>
		/// <param name="http">HTTP client for the decoder</param>
		/// <param name="context">Echoed back by the decoder</param>
		public AxisDecoder2Client(AxisHttpClient http, string context)
		{
			this.http = http;
			this.context = context;
		}

		/// <summary>
		/// Asks for something every Decoder 2 device has, to find out whether this is one
		/// </summary>
		public AxisD1110Result Probe()
		{
			return Send(MediaSourcePath, "getMediaSources", null).Result;
		}

		/// <summary>
		/// Checks that the decoder answers. Success does not depend on anything being on screen: a new decoder has nothing to play.
		/// ConfigurationId is the playing sequence, or null when the decoder did not say
		/// </summary>
		public AxisD1110Result Poll()
		{
			var result = Send(MediaSourcePath, "getMediaSources", null).Result;
			if (!result.Success) return result;

			var position = Send(PlayerPath, "getCurrentPosition", null);
			var sequence = position.Result.Success && position.Data != null ? position.Data.Value<int?>("sequenceId") : null;

			if (sequence.HasValue)
			{
				playingSequence = sequence.Value;
				result.ConfigurationId = SequenceName(sequence.Value);
			}

			return result;
		}

		/// <summary>
		/// Shows up to two streams: none stops playback, one is full screen, two are side by side
		/// </summary>
		/// <param name="streams">Streams to show, in pane order. Null entries are left out</param>
		public AxisD1110Result Show(IList<AxisD1110StreamConfig> streams)
		{
			var shown = (streams ?? new AxisD1110StreamConfig[0]).Where(s => s != null).ToList();

			if (shown.Count > AxisD1110Layout.PaneCount)
			{
				throw new ArgumentException("At most " + AxisD1110Layout.PaneCount + " streams can be shown", "streams");
			}

			if (shown.Count == 0) return Stop();

			var result = TryShow(shown);

			// somebody may have deleted what we stored (a factory default, or the decoder's own web page). Store it again, once
			if (!result.Success && result.ErrorCode > 0 && !IsHttpError(result.ErrorCode))
			{
				Forget();
				result = TryShow(shown);
			}

			return result;
		}

		/// <summary>
		/// Sends any Decoder 2 method. The CGI is picked from the method name
		/// </summary>
		public AxisD1110Result SendRaw(string method, JObject parameters)
		{
			return Send(PathFor(method), method, parameters).Result;
		}

		private AxisD1110Result Stop()
		{
			var result = Send(PlayerPath, "stopSequence", null).Result;
			if (result.Success)
			{
				playingSequence = -1;
				result.ConfigurationId = string.Empty;
			}

			return result;
		}

		private AxisD1110Result TryShow(IList<AxisD1110StreamConfig> shown)
		{
			var sourceIds = new List<int>();

			foreach (var stream in shown)
			{
				int sourceId;
				var stored = StoreStream(stream, out sourceId);
				if (!stored.Success) return stored;
				sourceIds.Add(sourceId);
			}

			var sequenceId = playingSequence == SequenceIds[0] ? SequenceIds[1] : SequenceIds[0];

			var result = Send(LayoutPath, "setSequence", BuildSequence(sequenceId, sourceIds)).Result;
			if (!result.Success) return Named(result, "setSequence");

			var play = new JObject { { "id", sequenceId } };
			result = Send(PlayerPath, "playSequence", play).Result;

			if (!result.Success && !IsHttpError(result.ErrorCode))
			{
				// Axis documents stop, then play, for changing from one sequence to another
				Send(PlayerPath, "stopSequence", null);
				result = Send(PlayerPath, "playSequence", play).Result;
			}

			if (!result.Success) return Named(result, "playSequence");

			playingSequence = sequenceId;
			result.ConfigurationId = SequenceName(sequenceId);
			return result;
		}

		private AxisD1110Result StoreStream(AxisD1110StreamConfig stream, out int sourceId)
		{
			sourceId = -1;

			AxisStreamUrl url;
			if (!AxisStreamUrl.TryParse(stream.Url, out url))
			{
				return new AxisD1110Result { ErrorCode = -3, ErrorMessage = "The stream URL cannot be read" };
			}

			var username = string.IsNullOrEmpty(stream.Username) ? url.Username : stream.Username;
			var password = string.IsNullOrEmpty(stream.Username) ? url.Password : stream.Password;

			string host;
			int port;
			SplitHostPort(url.HostPort, out host, out port);

			var deviceId = ExternalDeviceId(host, port);
			var login = StoreLogin(deviceId, host, port, username ?? string.Empty, password ?? string.Empty);
			if (!login.Success) return Named(login, "camera login");

			return StoreMediaSource(BuildMediaSource(deviceId, url, stream), out sourceId);
		}

		private AxisD1110Result StoreLogin(string deviceId, string host, int port, string username, string password)
		{
			var fingerprint = username + "\n" + password;

			string stored;
			if (storedLogins.TryGetValue(deviceId, out stored) && stored == fingerprint) return new AxisD1110Result { Success = true };

			var fields = new List<KeyValuePair<string, string>>
			{
				new KeyValuePair<string, string>("schemaversion", "2"),
				new KeyValuePair<string, string>("id", deviceId),
				new KeyValuePair<string, string>("description", OwnedPrefix + " " + host)
			};

			// the API wants a user and password whenever there is an address
			fields.Add(new KeyValuePair<string, string>("address", host));
			fields.Add(new KeyValuePair<string, string>("username", username));
			fields.Add(new KeyValuePair<string, string>("password", password));
			if (port > 0) fields.Add(new KeyValuePair<string, string>("port", port.ToString()));

			var result = SendExternalDevice("create.cgi", fields);
			if (result.ErrorCode == DeviceAlreadyExistsCode) result = SendExternalDevice("update.cgi", fields);

			if (result.Success) storedLogins[deviceId] = fingerprint;
			return result;
		}

		private AxisD1110Result StoreMediaSource(JObject source, out int sourceId)
		{
			sourceId = -1;

			var known = LoadMediaSources();
			if (!known.Success) return Named(known, "getMediaSources");

			var signature = Signature(source);
			if (ownedSources.TryGetValue(signature, out sourceId)) return new AxisD1110Result { Success = true };

			sourceId = -1;
			for (var id = FirstMediaSourceId; id <= LastMediaSourceId; id++)
			{
				if (usedSourceIds.Contains(id)) continue;
				sourceId = id;
				break;
			}

			if (sourceId < 0) return new AxisD1110Result { ErrorCode = -3, ErrorMessage = "The decoder has no free media source id" };

			source.AddFirst(new JProperty("mediaSourceId", sourceId));

			var result = Send(MediaSourcePath, "setMediaSources", new JObject { { "mediaSources", new JArray { source } } }).Result;
			if (!result.Success) return Named(result, "setMediaSources");

			ownedSources[signature] = sourceId;
			usedSourceIds.Add(sourceId);
			return result;
		}

		// what is on the decoder already is used again, so restarting the program does not fill it up
		private AxisD1110Result LoadMediaSources()
		{
			if (ownedSources != null) return new AxisD1110Result { Success = true };

			var answer = Send(MediaSourcePath, "getMediaSources", null);
			if (!answer.Result.Success) return answer.Result;

			var owned = new Dictionary<string, int>();
			var used = new HashSet<int>();
			var sources = answer.Data == null ? null : answer.Data["mediaSources"] as JArray;

			foreach (var source in (sources ?? new JArray()).OfType<JObject>())
			{
				var id = source.Value<int?>("mediaSourceId");
				if (!id.HasValue) continue;

				used.Add(id.Value);

				if ((source.Value<string>("description") ?? string.Empty).StartsWith(OwnedPrefix, StringComparison.Ordinal))
				{
					owned[Signature(source)] = id.Value;
				}
			}

			ownedSources = owned;
			usedSourceIds = used;
			return answer.Result;
		}

		private void Forget()
		{
			storedLogins.Clear();
			ownedSources = null;
			usedSourceIds = null;
		}

		/// <summary>
		/// Id the decoder stores a camera's address and login under
		/// </summary>
		public static string ExternalDeviceId(string host, int port)
		{
			var id = "pepperdash-" + Regex.Replace(host ?? string.Empty, "[^A-Za-z0-9]", "-");
			return port > 0 ? id + "-" + port : id;
		}

		/// <summary>
		/// Builds one entry of setMediaSources, without its id. Axis cameras are described by their stream settings,
		/// any other URL is passed on as it is. The login is never part of it
		/// </summary>
		public static JObject BuildMediaSource(string externalDeviceId, AxisStreamUrl url, AxisD1110StreamConfig stream)
		{
			var target = new JObject { { "externalIPDeviceInfoId", externalDeviceId } };

			if (string.Equals(url.Path, AxisStreamUrl.DefaultCameraPath, StringComparison.OrdinalIgnoreCase))
			{
				target.Add("manufacturer", "com.axis.camera");
				target.Add("externalIPDeviceStreamParameters", StreamParameters(url.Query, stream.VideoCodec));
			}
			else
			{
				target.Add("manufacturer", "other");
				target.Add("videoUri", string.Format("{0}://{1}{2}{3}", url.Scheme, url.HostPort, url.Path,
					string.IsNullOrEmpty(url.Query) ? string.Empty : "?" + url.Query));
			}

			return new JObject
			{
				{ "name", Truncate(string.IsNullOrEmpty(stream.Name) ? url.HostPort : stream.Name, 64) },
				{ "description", OwnedPrefix },
				{ "hasAudio", !string.IsNullOrEmpty(stream.AudioCodec) },
				{ "mediaSourceType", "stream" },
				{ "stream", target }
			};
		}

		/// <summary>
		/// Stream settings for an Axis camera: what the URL asks for, plus the camera number and codec when it does not say
		/// </summary>
		public static string StreamParameters(string query, string videoCodec)
		{
			var parts = (query ?? string.Empty).Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries).ToList();

			if (!parts.Any(p => p.StartsWith("camera=", StringComparison.OrdinalIgnoreCase))) parts.Insert(0, "camera=1");
			if (!parts.Any(p => p.StartsWith("videocodec=", StringComparison.OrdinalIgnoreCase)))
			{
				parts.Add("videocodec=" + (string.IsNullOrEmpty(videoCodec) ? "h264" : videoCodec.ToLowerInvariant()));
			}

			return string.Join("&", parts);
		}

		/// <summary>
		/// Builds the setSequence params: one view. One source is full screen, two are 16:9 panes side by side, centred vertically
		/// </summary>
		public static JObject BuildSequence(int sequenceId, IList<int> sourceIds)
		{
			var segments = new JArray();

			for (var i = 0; i < sourceIds.Count; i++)
			{
				var single = sourceIds.Count == 1;

				segments.Add(new JObject
				{
					{ "mediaSourceId", sourceIds[i] },
					{ "actionOnPlaybackEnd", "triggerRestartPlayback" },
					{
						"pane", new JObject
						{
							{ "left", single ? 0.0 : i * 0.5 },
							{ "top", single ? 0.0 : 0.25 },
							{ "right", single ? 1.0 : i * 0.5 + 0.5 },
							{ "bottom", single ? 1.0 : 0.75 }
						}
					}
				});
			}

			return new JObject
			{
				{ "id", sequenceId },
				{ "name", OwnedPrefix + " " + sequenceId },
				// the decoder ignores the duration of a single view, but it has to be there and at least 1
				{ "views", new JArray { new JObject { { "duration", 30 }, { "segments", segments } } } }
			};
		}

		/// <summary>
		/// Reads a Decoder 2 answer. "error" means it failed. "data" is optional, some methods answer without it
		/// </summary>
		public static AxisD1110Result ParseResponse(string body, out JObject data)
		{
			data = null;

			JObject json;
			try
			{
				json = JObject.Parse(body ?? string.Empty);
			}
			catch (Exception ex)
			{
				return new AxisD1110Result { ErrorCode = -2, ErrorMessage = "Unreadable response: " + ex.Message };
			}

			var error = json["error"] as JObject;
			if (error != null)
			{
				return new AxisD1110Result { ErrorCode = error.Value<int?>("code") ?? -2, ErrorMessage = error.Value<string>("message") ?? "Unknown error" };
			}

			data = json["data"] as JObject;

			if (data == null && json["method"] == null)
			{
				return new AxisD1110Result { ErrorCode = -2, ErrorMessage = "Response had no data and no error" };
			}

			return new AxisD1110Result { Success = true };
		}

		/// <summary>
		/// Reads an answer of the External IP Device Information API (XML)
		/// </summary>
		public static AxisD1110Result ParseExternalDeviceResponse(string body)
		{
			try
			{
				var root = XDocument.Parse((body ?? string.Empty).Trim()).Root;

				if (root.Descendants().Any(e => e.Name.LocalName == "GeneralSuccess")) return new AxisD1110Result { Success = true };

				var code = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "ErrorCode");
				var description = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "Description");

				int number;
				return new AxisD1110Result
				{
					ErrorCode = code != null && int.TryParse(code.Value, out number) ? number : -2,
					ErrorMessage = description == null ? "Unknown error" : description.Value
				};
			}
			catch (Exception ex)
			{
				return new AxisD1110Result { ErrorCode = -2, ErrorMessage = "Unreadable response: " + ex.Message };
			}
		}

		private Answer Send(string path, string method, JObject parameters)
		{
			var request = new JObject { { "apiVersion", ApiVersion }, { "context", context }, { "method", method } };
			if (parameters != null) request.Add("params", parameters);

			var response = http.PostJson(method, path, request.ToString(Newtonsoft.Json.Formatting.None));

			var failure = TransportFailure(response);
			if (failure != null) return new Answer { Result = failure };

			JObject data;
			var result = ParseResponse(response.Body, out data);
			return new Answer { Result = result, Data = data };
		}

		private AxisD1110Result SendExternalDevice(string cgi, IList<KeyValuePair<string, string>> fields)
		{
			var response = http.PostForm(cgi, ExternalDevicePath + cgi, fields);
			return TransportFailure(response) ?? ParseExternalDeviceResponse(response.Body);
		}

		private static AxisD1110Result TransportFailure(AxisHttpResult response)
		{
			if (!response.GotResponse) return new AxisD1110Result { ErrorCode = -1, ErrorMessage = response.Error };
			if (!response.IsSuccessStatusCode) return new AxisD1110Result { ErrorCode = response.StatusCode, ErrorMessage = response.Describe() };
			return null;
		}

		// says which step failed, the decoder's own message is often just "Internal error"
		private static AxisD1110Result Named(AxisD1110Result result, string step)
		{
			result.ErrorMessage = step + ": " + result.ErrorMessage;
			return result;
		}

		// HTTP status codes and Decoder 2 error codes (1100, 2100 and up) and external device codes (10 to 210) do not overlap
		private static bool IsHttpError(int code)
		{
			return code < 0 || (code >= 300 && code < 600);
		}

		private static string Signature(JObject source)
		{
			var stream = source["stream"] as JObject;
			if (stream == null) return string.Empty;

			return string.Join("\n",
				stream.Value<string>("externalIPDeviceInfoId"),
				stream.Value<string>("manufacturer"),
				stream.Value<string>("externalIPDeviceStreamParameters"),
				stream.Value<string>("videoUri"),
				source.Value<bool?>("hasAudio") == true ? "audio" : "silent");
		}

		private static string PathFor(string method)
		{
			var name = method ?? string.Empty;
			if (name.IndexOf("MediaSources", StringComparison.OrdinalIgnoreCase) >= 0) return MediaSourcePath;
			if (name.IndexOf("Capabilities", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("UnsecureConnection", StringComparison.OrdinalIgnoreCase) >= 0) return CapabilitiesPath;
			if (Regex.IsMatch(name, "^(set|get|list|delete)Sequences?$", RegexOptions.IgnoreCase)) return LayoutPath;
			return PlayerPath;
		}

		private static string SequenceName(int id)
		{
			return "sequence " + id;
		}

		private static void SplitHostPort(string hostPort, out string host, out int port)
		{
			host = hostPort ?? string.Empty;
			port = 0;

			var colon = host.LastIndexOf(':');
			if (colon <= 0 || host.EndsWith("]", StringComparison.Ordinal)) return;
			if (!int.TryParse(host.Substring(colon + 1), out port)) return;

			host = host.Substring(0, colon);
			if (port == 554) port = 0;
		}

		private static string Truncate(string text, int length)
		{
			return text.Length <= length ? text : text.Substring(0, length);
		}

		private struct Answer
		{
			public AxisD1110Result Result;
			public JObject Data;
		}
	}
}
