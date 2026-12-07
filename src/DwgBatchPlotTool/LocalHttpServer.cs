// DwgBatchPlotTool — 本机 HTTP 服务 (不依赖 System.Net.HttpListener)
// 只监听 127.0.0.1, 供内置 HTML 界面通过 fetch 调用。
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace DwgBatchPlotTool
{
    /// <summary>端口占用等启动错误。</summary>
    internal sealed class LocalHttpException : Exception
    {
        public LocalHttpException(int errorCode, string message) : base(message)
        {
            ErrorCode = errorCode;
        }

        public int ErrorCode { get; private set; }
    }

    /// <summary>大小写不敏感的请求头集合。</summary>
    internal sealed class LocalHttpHeaderCollection
    {
        private readonly Dictionary<string, string> _headers =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string this[string name]
        {
            get
            {
                string value;
                return _headers.TryGetValue(name, out value) ? value : null;
            }
        }

        internal void Add(string name, string value)
        {
            if (string.IsNullOrEmpty(name)) return;
            _headers[name] = value ?? "";
        }
    }

    internal sealed class LocalHttpRequest
    {
        public Uri Url { get; private set; }
        public string HttpMethod { get; private set; }
        public Stream InputStream { get; private set; }
        public LocalHttpHeaderCollection Headers { get; private set; }

        internal LocalHttpRequest(Uri url, string method, byte[] body, LocalHttpHeaderCollection headers)
        {
            Url = url;
            HttpMethod = method;
            InputStream = new MemoryStream(body, false);
            Headers = headers;
        }
    }

    internal sealed class LocalHttpResponse
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private bool _closed;

        public int StatusCode { get; set; }
        public string ContentType { get; set; }
        public long ContentLength64 { get; set; }
        public Stream OutputStream { get; private set; }

        internal LocalHttpResponse(TcpClient client)
        {
            _client = client;
            _stream = client.GetStream();
            StatusCode = 200;
            ContentType = "text/plain; charset=utf-8";
            OutputStream = new MemoryStream();
        }

        /// <summary>把缓冲区里的内容作为完整 HTTP 响应写出并关闭连接。</summary>
        public void Close()
        {
            if (_closed) return;
            _closed = true;

            byte[] body = ((MemoryStream)OutputStream).ToArray();
            var head = new StringBuilder();
            head.Append("HTTP/1.1 ").Append(StatusCode).Append(' ').Append(Reason(StatusCode)).Append("\r\n");
            head.Append("Content-Type: ").Append(ContentType ?? "text/plain; charset=utf-8").Append("\r\n");
            head.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            head.Append("Cache-Control: no-store\r\n");
            head.Append("Connection: close\r\n\r\n");

            byte[] headBytes = Encoding.ASCII.GetBytes(head.ToString());
            try
            {
                _stream.Write(headBytes, 0, headBytes.Length);
                _stream.Write(body, 0, body.Length);
                _stream.Flush();
            }
            finally
            {
                try { _client.Close(); } catch { }
            }
        }

        private static string Reason(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 204: return "No Content";
                case 400: return "Bad Request";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 500: return "Internal Server Error";
                default: return "Status";
            }
        }
    }

    internal sealed class LocalHttpContext
    {
        private static readonly byte[] HeaderEnd = { 13, 10, 13, 10 };

        private readonly TcpClient _client;
        private readonly Uri _baseUri;

        public LocalHttpRequest Request { get; private set; }
        public LocalHttpResponse Response { get; private set; }

        internal LocalHttpContext(TcpClient client, Uri baseUri)
        {
            _client = client;
            _baseUri = baseUri;
            Response = new LocalHttpResponse(client);
        }

        /// <summary>同步读完请求行、请求头和请求体；本地界面请求量很小, 不值得为此引入复杂状态机。</summary>
        internal void ReadRequest()
        {
            NetworkStream ns = _client.GetStream();
            ns.ReadTimeout = 30000;
            ns.WriteTimeout = 30000;

            byte[] all = ReadHeaderBlock(ns);
            int end = IndexOf(all, HeaderEnd);
            if (end < 0) throw new IOException("HTTP 请求头不完整");

            string head = Encoding.UTF8.GetString(all, 0, end);
            string[] lines = head.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            if (lines.Length == 0 || string.IsNullOrEmpty(lines[0])) throw new IOException("HTTP 请求行为空");

            string[] first = lines[0].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (first.Length < 2) throw new IOException("HTTP 请求行无效");
            string method = first[0].ToUpperInvariant();
            string target = first[1];

            var headers = new LocalHttpHeaderCollection();
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0) continue;
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                headers.Add(line.Substring(0, colon).Trim(), line.Substring(colon + 1).Trim());
            }

            byte[] prefix = SubArray(all, end + HeaderEnd.Length, all.Length - end - HeaderEnd.Length);
            int pos = 0;

            if (string.Equals(headers["Expect"], "100-continue", StringComparison.OrdinalIgnoreCase))
            {
                byte[] continueLine = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                ns.Write(continueLine, 0, continueLine.Length);
                ns.Flush();
            }

            byte[] body;
            string transfer = headers["Transfer-Encoding"] ?? "";
            if (transfer.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
                body = ReadChunked(ns, prefix, ref pos);
            else
                body = ReadContentLength(ns, prefix, ref pos, headers);

            Uri url;
            try { url = new Uri(_baseUri, target); }
            catch { url = _baseUri; }

            Request = new LocalHttpRequest(url, method, body, headers);
        }

        private static byte[] ReadHeaderBlock(NetworkStream ns)
        {
            using (var ms = new MemoryStream())
            {
                var buf = new byte[8192];
                while (true)
                {
                    int n = ns.Read(buf, 0, buf.Length);
                    if (n <= 0) throw new IOException("连接已关闭");
                    ms.Write(buf, 0, n);
                    byte[] data = ms.ToArray();
                    if (IndexOf(data, HeaderEnd) >= 0) return data;
                    if (data.Length > 1024 * 1024) throw new IOException("请求头过大");
                }
            }
        }

        private static byte[] ReadContentLength(NetworkStream ns, byte[] prefix, ref int pos,
            LocalHttpHeaderCollection headers)
        {
            string raw = headers["Content-Length"];
            int length;
            if (string.IsNullOrEmpty(raw) || !int.TryParse(raw, out length) || length <= 0)
                return SubArray(prefix, pos, prefix.Length - pos);

            using (var ms = new MemoryStream(length))
            {
                CopyExactly(ns, prefix, ref pos, ms, length);
                return ms.ToArray();
            }
        }

        private static byte[] ReadChunked(NetworkStream ns, byte[] prefix, ref int pos)
        {
            using (var ms = new MemoryStream())
            {
                while (true)
                {
                    string line = ReadLine(ns, prefix, ref pos);
                    if (line == null) throw new IOException("分块请求提前结束");
                    int semi = line.IndexOf(';');
                    if (semi >= 0) line = line.Substring(0, semi);
                    int size;
                    if (!int.TryParse(line.Trim(), System.Globalization.NumberStyles.HexNumber,
                            System.Globalization.CultureInfo.InvariantCulture, out size))
                        throw new IOException("分块长度无效");

                    if (size == 0)
                    {
                        while (true)
                        {
                            string trailer = ReadLine(ns, prefix, ref pos);
                            if (trailer == null || trailer.Length == 0) break;
                        }
                        break;
                    }

                    CopyExactly(ns, prefix, ref pos, ms, size);
                    ReadLine(ns, prefix, ref pos); // 块后的 CRLF
                }
                return ms.ToArray();
            }
        }

        private static string ReadLine(NetworkStream ns, byte[] prefix, ref int pos)
        {
            using (var ms = new MemoryStream())
            {
                while (true)
                {
                    int b;
                    if (pos < prefix.Length) b = prefix[pos++];
                    else b = ns.ReadByte();

                    if (b < 0) return ms.Length == 0 ? null : Encoding.ASCII.GetString(ms.ToArray());
                    if (b == 10)
                    {
                        byte[] bytes = ms.ToArray();
                        int len = bytes.Length;
                        if (len > 0 && bytes[len - 1] == 13) len--;
                        return Encoding.ASCII.GetString(bytes, 0, len);
                    }

                    ms.WriteByte((byte)b);
                    if (ms.Length > 65536) throw new IOException("请求行过长");
                }
            }
        }

        private static void CopyExactly(NetworkStream ns, byte[] prefix, ref int pos, Stream dest, int count)
        {
            while (count > 0)
            {
                if (pos < prefix.Length)
                {
                    int n = Math.Min(count, prefix.Length - pos);
                    dest.Write(prefix, pos, n);
                    pos += n;
                    count -= n;
                    continue;
                }

                var buf = new byte[8192];
                int read = ns.Read(buf, 0, Math.Min(buf.Length, count));
                if (read <= 0) throw new IOException("请求体提前结束");
                dest.Write(buf, 0, read);
                count -= read;
            }
        }

        private static int IndexOf(byte[] data, byte[] pattern)
        {
            for (int i = 0; i + pattern.Length <= data.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < pattern.Length; j++)
                {
                    if (data[i + j] != pattern[j]) { ok = false; break; }
                }
                if (ok) return i;
            }
            return -1;
        }

        private static byte[] SubArray(byte[] data, int offset, int count)
        {
            if (count <= 0) return new byte[0];
            var result = new byte[count];
            Buffer.BlockCopy(data, offset, result, 0, count);
            return result;
        }
    }

    /// <summary>提供与 HttpListener 相同调用形态的本机监听器。</summary>
    internal sealed class LocalHttpListener
    {
        private readonly object _sync = new object();
        private readonly Queue<LocalHttpContext> _queue = new Queue<LocalHttpContext>();
        private TcpListener _tcp;
        private Uri _baseUri;
        private ContextResult _pending;
        private bool _accepting;
        private bool _closed;

        public Collection<string> Prefixes { get; private set; }

        public LocalHttpListener()
        {
            Prefixes = new Collection<string>();
        }

        public void Start()
        {
            if (_closed) throw new ObjectDisposedException("LocalHttpListener");
            if (Prefixes.Count == 0) throw new InvalidOperationException("没有监听地址");

            Uri prefix;
            try { prefix = new Uri(Prefixes[0]); }
            catch (UriFormatException ex) { throw new LocalHttpException(0, ex.Message); }

            if (!string.Equals(prefix.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                throw new LocalHttpException(0, "只支持 http 前缀");

            IPAddress ip;
            if (string.Equals(prefix.Host, "localhost", StringComparison.OrdinalIgnoreCase))
                ip = IPAddress.Loopback;
            else if (!IPAddress.TryParse(prefix.Host, out ip))
                throw new LocalHttpException(0, "监听地址必须是 IP");

            _baseUri = new Uri("http://" + ip + ":" + prefix.Port + "/");
            _tcp = new TcpListener(ip, prefix.Port);
            try
            {
                _tcp.Start();
            }
            catch (SocketException ex)
            {
                throw new LocalHttpException(ex.ErrorCode, ex.Message);
            }
        }

        public IAsyncResult BeginGetContext(AsyncCallback callback, object state)
        {
            if (_closed) throw new ObjectDisposedException("LocalHttpListener");

            var result = new ContextResult(state, callback);
            lock (_sync)
            {
                if (_queue.Count > 0)
                {
                    result.SetContext(_queue.Dequeue());
                    return result;
                }
                if (_pending != null) throw new InvalidOperationException("已有等待中的 GetContext 请求");
                _pending = result;
                if (!_accepting)
                {
                    _accepting = true;
                    ThreadPool.QueueUserWorkItem(delegate { AcceptLoop(); });
                }
            }
            return result;
        }

        public LocalHttpContext EndGetContext(IAsyncResult ar)
        {
            var result = ar as ContextResult;
            if (result == null) throw new ArgumentException("无效的异步结果", "ar");
            result.WaitHandle.WaitOne();
            if (result.Error != null) throw result.Error;
            return result.Context;
        }

        public void Stop()
        {
            lock (_sync)
            {
                _closed = true;
                if (_pending != null)
                {
                    _pending.SetError(new ObjectDisposedException("LocalHttpListener"));
                    _pending = null;
                }
                while (_queue.Count > 0)
                {
                    try { _queue.Dequeue().Response.Close(); } catch { }
                }
            }
            if (_tcp != null)
            {
                try { _tcp.Stop(); } catch { }
            }
        }

        public void Close() { Stop(); }

        private void AcceptLoop()
        {
            while (!_closed)
            {
                TcpClient client;
                try
                {
                    if (_tcp == null) return;
                    client = _tcp.AcceptTcpClient();
                }
                catch (SocketException) { return; }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { return; }

                LocalHttpContext ctx;
                try
                {
                    ctx = new LocalHttpContext(client, _baseUri);
                    ctx.ReadRequest();
                }
                catch
                {
                    try { client.Close(); } catch { }
                    continue;
                }

                ContextResult pending = null;
                lock (_sync)
                {
                    if (_pending != null)
                    {
                        pending = _pending;
                        _pending = null;
                    }
                    else
                    {
                        _queue.Enqueue(ctx);
                    }
                }
                if (pending != null) pending.SetContext(ctx);
            }
        }

        private sealed class ContextResult : IAsyncResult
        {
            private readonly AsyncCallback _callback;

            public ContextResult(object state, AsyncCallback callback)
            {
                AsyncState = state;
                _callback = callback;
            }

            public object AsyncState { get; private set; }
            public WaitHandle AsyncWaitHandle { get { return WaitHandle; } }
            public bool CompletedSynchronously { get; private set; }
            public bool IsCompleted { get; private set; }
            public ManualResetEvent WaitHandle { get; private set; } =
                new ManualResetEvent(false);
            public LocalHttpContext Context { get; private set; }
            public Exception Error { get; private set; }

            public void SetContext(LocalHttpContext ctx)
            {
                Context = ctx;
                Finish(false);
            }

            public void SetError(Exception error)
            {
                Error = error;
                Finish(false);
            }

            private void Finish(bool sync)
            {
                CompletedSynchronously = sync;
                IsCompleted = true;
                WaitHandle.Set();
                if (_callback != null) _callback(this);
            }
        }
    }
}
