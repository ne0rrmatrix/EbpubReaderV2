using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Channels;
using DisplayBook.App.Services.Sync;

namespace DisplayBook.DeviceTests.Support;

/// <summary>
/// The Realtime Database REST API that PositionSyncService calls, on <see cref="FakeNetwork.Firebase"/>: a GET reads
/// a node (JSON null when it's empty), a PUT writes one, and a GET that accepts text/event-stream streams the node as
/// the database does: a <c>put</c> event with its current value, then another for every change, until the app
/// closes the stream.
/// </summary>
static class FakeRealtimeDatabase
{
	/// <summary>The user FakeFirebase and the reader tests sign in as.</summary>
	public const string UserId = "user-1";

	static readonly Lock gate = new();
	static readonly Dictionary<string, string> nodes = [];
	static readonly List<(string Path, Channel<string> Events)> streams = [];

	/// <summary>
	/// How long a plain read takes to answer. A real database takes a moment, which lets the reader page appear
	/// before the book it opens has finished loading; with no delay the book always loads first.
	/// </summary>
	public static TimeSpan ReadDelay { get; set; }

	public static void Serve()
	{
		ReadDelay = TimeSpan.Zero;
		lock (gate)
		{
			nodes.Clear();
			foreach ((_, Channel<string> events) in streams)
			{
				events.Writer.TryComplete();
			}

			streams.Clear();
		}

		string host = new Uri(FirebaseOptions.DatabaseUrl).Host;
		FakeNetwork.Firebase.On(request => request.RequestUri!.Host == host, async request =>
		{
			if (request.Method == HttpMethod.Get && !IsStream(request) && ReadDelay > TimeSpan.Zero)
			{
				await Task.Delay(ReadDelay);
			}

			return Respond(request);
		});
	}

	static bool IsStream(HttpRequestMessage request) =>
		request.Headers.Accept.Any(accept => accept.MediaType == "text/event-stream");

	/// <summary>
	/// Saves a position as another device would. With <paramref name="streamIt"/> it also goes to every open watch,
	/// as the real database sends it; without, it's as if this device's stream was down (the app in the background),
	/// so it only sees the change when it next reads or reconnects.
	/// </summary>
	public static void SetPosition(string contentHash, string resourceHref, DateTimeOffset updatedAt, bool streamIt = true, int charOffset = 0) =>
		Write(PositionPath(contentHash), $$$"""
			{"resourceHref":"{{{resourceHref}}}","charOffset":{{{charOffset}}},"page":0,"pageCount":1,"updatedAt":{{{updatedAt.ToUnixTimeMilliseconds()}}}}
			""", streamIt);

	/// <summary>The position saved for a book, as JSON, or null.</summary>
	public static string? GetPosition(string contentHash)
	{
		lock (gate)
		{
			return nodes.GetValueOrDefault(PositionPath(contentHash));
		}
	}

	static string PositionPath(string contentHash) => $"/users/{UserId}/positions/{contentHash}.json";

	static HttpResponseMessage Respond(HttpRequestMessage request)
	{
		string path = request.RequestUri!.AbsolutePath;
		if (request.Method == HttpMethod.Put)
		{
			string body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
			Write(path, body, streamIt: true);
			return FakeServer.Text(HttpStatusCode.OK, body);
		}

		if (request.Method != HttpMethod.Get)
		{
			return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
		}

		lock (gate)
		{
			string value = nodes.GetValueOrDefault(path) ?? "null";
			if (!IsStream(request))
			{
				return FakeServer.Text(HttpStatusCode.OK, value);
			}

			Channel<string> events = Channel.CreateUnbounded<string>();
			events.Writer.TryWrite(PutEvent(value));
			streams.Add((path, events));
			return new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StreamContent(new EventStream(events)) { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } },
			};
		}
	}

	static void Write(string path, string json, bool streamIt)
	{
		lock (gate)
		{
			nodes[path] = json.Trim();
			if (!streamIt)
			{
				return;
			}

			foreach ((string streamPath, Channel<string> events) in streams)
			{
				if (streamPath == path)
				{
					events.Writer.TryWrite(PutEvent(nodes[path]));
				}
			}
		}
	}

	static string PutEvent(string data) => "event: put\ndata: {\"path\":\"/\",\"data\":" + data + "}\n\n";

	static void EndStream(Channel<string> events)
	{
		events.Writer.TryComplete();
		lock (gate)
		{
			streams.RemoveAll(stream => stream.Events == events);
		}
	}

	/// <summary>A response body that hands out the events written to a channel, and ends when the app closes it.</summary>
	sealed class EventStream(Channel<string> events) : Stream
	{
		byte[] current = [];
		int offset;

		public override bool CanRead => true;

		public override bool CanSeek => false;

		public override bool CanWrite => false;

		public override long Length => throw new NotSupportedException();

		public override long Position
		{
			get => throw new NotSupportedException();
			set => throw new NotSupportedException();
		}

		public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
		{
			while (offset >= current.Length)
			{
				if (!await events.Reader.WaitToReadAsync(cancellationToken))
				{
					return 0;
				}

				if (events.Reader.TryRead(out string? next))
				{
					current = Encoding.UTF8.GetBytes(next);
					offset = 0;
				}
			}

			int count = Math.Min(buffer.Length, current.Length - offset);
			current.AsMemory(offset, count).CopyTo(buffer);
			offset += count;
			return count;
		}

		public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
			ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

		public override int Read(byte[] buffer, int offset, int count) =>
			ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

		public override void Flush()
		{
			// Read-only.
		}

		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

		public override void SetLength(long value) => throw new NotSupportedException();

		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				EndStream(events);
			}

			base.Dispose(disposing);
		}
	}
}
