// TwinCAT MCP preview write guard. Installed with Page.addScriptToEvaluateOnNewDocument before any navigation, so
// it runs in every document of a preview tab (frames included) before TcHmi's own scripts.
//
// TcHmi reaches its server through one WebSocket (ServerManager: new WebSocket(uri), then socket.send(JSON)). Every
// request is a JSON object {"requestType":"ReadWrite"|"Subscription","id":N,"commands":[{"symbol":..., "writeValue":
// ...}]}. The guard wraps WebSocket.prototype.send and lets a frame through only when every command in it is a read:
// only read command options, and either a data symbol (PLC1.MAIN.x) or a server function on the read-only list,
// without a writeValue; or a query function (handshake, schema and event subscriptions) whose writeValue only selects
// what it returns; or the designer's own registration and content requests. Anything else is dropped, recorded in
// window.__tcmcpGuard, and answered with a synthetic error response with the request's id, because TcHmi queues
// requests one at a time and an unanswered request would stall every later one.
//
// It also points every WebSocket at the previewed page's own host and port (a stale port in engineering.html must
// never reach another server, such as the user's live engineering server on another port), refuses HTTP requests
// other than GET, HEAD and OPTIONS (fetch, XHR, sendBeacon, form posts), and refuses the ways out of the guarded tab:
// new windows (window.open, links and forms that target one) and the socket APIs it does not wrap (WebSocketStream,
// WebTransport, service workers).
//
// Page code runs after the guard and may replace any built-in (Object.prototype.hasOwnProperty, String.prototype.*,
// JSON.stringify, URL getters, WebSocket.prototype.readyState). The guard therefore captures every built-in it uses
// when it starts and never calls a method through an object the page can reach. It sends a frame only when the frame
// is exactly what JSON.stringify makes of its own parse (no duplicate keys, no whitespace), so the server cannot read
// a frame differently from the guard: TcHmi itself always sends JSON.stringify output.
//
// The C# side (HmiPreviewGuard) replaces the configuration placeholder below with JSON:
//   { mode: "block"|"monitor", dataSymbolPrefixes: [...], readOnlyFunctions: [...], queryFunctions: [...],
//     readCommandOptions: [...], requestTypes: [...], engineeringEvent: { symbol, domain, name, commands: [...] } | null,
//     maxRecords: N, recordFrames: bool }
// "monitor" lets everything through and records what it would have blocked (the guard disabled with AllowAdsWrites).
(function () {
  'use strict';
  var config = /*__TCMCP_GUARD_CONFIG__*/ null;
  if (!config || Object.prototype.hasOwnProperty.call(window, '__tcmcpGuard')) return;

  // ---- Built-ins, captured before any page script runs -------------------------------------------------------
  var FunctionCall = Function.prototype.call;
  var uncurry = function (fn) { return FunctionCall.bind(fn); };
  var apply = uncurry(Function.prototype.apply);
  var hasOwn = uncurry(Object.prototype.hasOwnProperty);
  var isArray = Array.isArray;
  var objectKeys = Object.keys;
  var create = Object.create;
  var freeze = Object.freeze;
  var defineProperty = Object.defineProperty;
  var getOwnDescriptor = Object.getOwnPropertyDescriptor;
  var StringOf = String;
  var strSlice = uncurry(String.prototype.slice);
  var strIndexOf = uncurry(String.prototype.indexOf);
  var strCharCodeAt = uncurry(String.prototype.charCodeAt);
  var strToUpper = uncurry(String.prototype.toUpperCase);
  var strToLower = uncurry(String.prototype.toLowerCase);
  var nativeParse = JSON.parse;
  var nativeStringify = JSON.stringify;
  var dateNow = Date.now;
  var nativeSetTimeout = window.setTimeout;
  var nativeDispatch = uncurry(EventTarget.prototype.dispatchEvent);
  var nativeAddListener = uncurry(EventTarget.prototype.addEventListener);
  var preventDefault = uncurry(Event.prototype.preventDefault);
  var stopImmediate = uncurry(Event.prototype.stopImmediatePropagation);
  var composedPath = uncurry(Event.prototype.composedPath);
  var NativeMessageEvent = window.MessageEvent;
  var NativeProgressEvent = window.ProgressEvent;
  var NativeURL = window.URL;
  var NativeProxy = Proxy;
  var reflectConstruct = Reflect.construct;
  var promiseReject = Promise.reject.bind(Promise);
  var NativeTypeError = TypeError;
  var NativeDOMException = window.DOMException;
  function getter(proto, name) {
    var d = proto && getOwnDescriptor(proto, name);
    return d && d.get ? uncurry(d.get) : null;
  }
  var urlProtocol = getter(NativeURL.prototype, 'protocol');
  var urlHost = getter(NativeURL.prototype, 'host');
  var urlPathname = getter(NativeURL.prototype, 'pathname');
  var urlSearch = getter(NativeURL.prototype, 'search');
  var elementTagName = getter(window.Element && Element.prototype, 'tagName');
  var getAttribute = window.Element ? uncurry(Element.prototype.getAttribute) : null;
  var querySelector = window.Document ? uncurry(Document.prototype.querySelector) : null;
  var submitEventSubmitter = getter(window.SubmitEvent && SubmitEvent.prototype, 'submitter');

  var monitor = config.mode === 'monitor';
  var maxRecords = config.maxRecords > 0 ? config.maxRecords : 500;

  function toSet(list) {
    var set = create(null);
    list = list || [];
    for (var i = 0; i < list.length; i++) set[StringOf(list[i])] = true;
    return set;
  }

  var prefixes = [];
  for (var pi = 0; config.dataSymbolPrefixes && pi < config.dataSymbolPrefixes.length; pi++) prefixes[pi] = StringOf(config.dataSymbolPrefixes[pi]);
  var readOnlyFunctions = toSet(config.readOnlyFunctions);
  var queryFunctions = toSet(config.queryFunctions);
  var engineeringRule = config.engineeringEvent || null;
  var engineeringCommands = toSet(engineeringRule ? engineeringRule.commands : []);
  var readOptions = toSet(config.readCommandOptions);
  var requestTypes = toSet(config.requestTypes);
  var readMethods = toSet(['GET', 'HEAD', 'OPTIONS']);
  // Fields the server reads, by their lower-case spelling. A field spelled differently from the framework's spelling
  // ("WriteValue") could be read as that field by a lenient server while the guard does not see it, so it is refused.
  var requestFields = toLowerMap(['requestType', 'id', 'commands']);
  var commandFields = toLowerMap(['symbol', 'writeValue', 'commandOptions']);
  function toLowerMap(list) {
    var map = create(null);
    for (var i = 0; i < list.length; i++) map[strToLower(list[i])] = list[i];
    return map;
  }

  // ---- The record the C# side reads ------------------------------------------------------------------------
  // Null-prototype entries with primitive values only, kept in null-prototype stores, so nothing a page does to
  // Array.prototype, Object.prototype or JSON can hide or change what was recorded.
  function Store() { this.items = create(null); this.count = 0; }
  var blocked = new Store();
  var frames = new Store();
  var redirects = new Store();
  var counters = { allowed: 0, blocked: 0, dropped: 0 };

  function add(store, entry) {
    if (store.count >= maxRecords) return false;
    store.items[store.count] = entry;
    store.count++;
    return true;
  }

  function storeJson(store) {
    var out = '[';
    for (var i = 0; i < store.count; i++) out += (i ? ',' : '') + nativeStringify(store.items[i]);
    return out + ']';
  }

  function entry(fields) {
    var e = create(null);
    var keys = objectKeys(fields);
    for (var i = 0; i < keys.length; i++) e[keys[i]] = fields[keys[i]];
    return e;
  }

  function lock(target, name, value) {
    try {
      defineProperty(target, name, { value: value, writable: false, configurable: false, enumerable: false });
    } catch (e) { }
  }

  var api = create(null);
  api.version = 2;
  api.mode = monitor ? 'monitor' : 'block';
  // One JSON string, so the report is built inside the guard and the page's JSON.stringify never touches it.
  api.report = function () {
    return '{"mode":' + nativeStringify(api.mode)
      + ',"blocked":' + storeJson(blocked)
      + ',"redirects":' + storeJson(redirects)
      + ',"counters":{"allowed":' + counters.allowed + ',"blocked":' + counters.blocked + ',"dropped":' + counters.dropped + '}}';
  };
  api.frames = function () { return storeJson(frames); };
  freeze(api);
  lock(window, '__tcmcpGuard', api);

  // ---- Helpers -----------------------------------------------------------------------------------------------
  // Array-likes without a prototype: writing an index of a real array runs any setter a page put on
  // Array.prototype, which could swallow a reason or swap an argument after it was checked.
  function newList() { var l = create(null); l.length = 0; return l; }
  function push(l, value) { l[l.length] = value; l.length++; }

  function own(obj, key) { return obj !== null && typeof obj === 'object' && hasOwn(obj, key) ? obj[key] : undefined; }

  // Text for a value without running page code (no toString of objects).
  function text(value) {
    switch (typeof value) {
      case 'string': return value;
      case 'number':
      case 'boolean': return '' + value;
      case 'undefined': return 'undefined';
      default: return value === null ? 'null' : '[' + typeof value + ']';
    }
  }

  function cut(value, max) {
    var s = text(value);
    if (s.length <= max) return s;
    var end = max;
    var code = strCharCodeAt(s, end - 1);
    if (code >= 0xd800 && code <= 0xdbff) end--;
    return strSlice(s, 0, end) + '...';
  }

  // Data symbols are the mapped PLC symbols of the server's ADS runtimes: "PLC1.MAIN.x", "PLC1.MAIN.arr[2]",
  // "PLC1.MAIN.st::member". The runtime name alone is not a data symbol.
  function isDataSymbol(symbol) {
    for (var i = 0; i < prefixes.length; i++) {
      var p = prefixes[i];
      if (symbol.length > p.length && strSlice(symbol, 0, p.length) === p) {
        var next = strSlice(symbol, p.length, p.length + 1);
        if (next === '.' || next === ':' || next === '[') return true;
      }
    }
    return false;
  }

  // A short, secret-free description of a write value: its type, a number or boolean, or the length of a string.
  function summarize(value) {
    if (value === null) return 'null';
    switch (typeof value) {
      case 'boolean':
      case 'number':
        return '' + value;
      case 'string':
        return 'string(' + value.length + ')';
      case 'object':
        if (isArray(value)) return 'array(' + value.length + ')';
        var keys = objectKeys(value);
        var out = 'object{';
        for (var i = 0; i < keys.length && i < 6; i++) out += (i ? ',' : '') + cut(keys[i], 40);
        return out + (keys.length > 6 ? ',...' : '') + '}';
      default:
        return typeof value;
    }
  }

  // Null when every field is spelled the way the framework spells it, else the first field that is not.
  function oddField(obj, fields) {
    var keys = objectKeys(obj);
    for (var i = 0; i < keys.length; i++) {
      var known = fields[strToLower(keys[i])];
      if (known !== undefined && known !== keys[i]) return keys[i];
    }
    return null;
  }

  // ---- Classification ----------------------------------------------------------------------------------------
  // Classifies one command. Returns null for a read, else the reason it is not one.
  function classifyCommand(command) {
    if (command === null || typeof command !== 'object' || isArray(command)) return { kind: 'malformed', detail: 'command is not an object' };
    var symbol = own(command, 'symbol');
    if (typeof symbol !== 'string' || symbol.length === 0) return { kind: 'malformed', detail: 'command has no symbol' };
    var odd = oddField(command, commandFields);
    if (odd !== null) return { kind: 'malformed', symbol: symbol, detail: 'command field ' + cut(odd, 60) };
    var data = isDataSymbol(symbol);
    // "Diagnostics::LICENSE" reads one member of the Diagnostics symbol; the list names the symbol.
    var separator = strIndexOf(symbol, '::');
    var name = separator < 0 ? symbol : strSlice(symbol, 0, separator);
    var event = engineeringEvent(command, symbol);
    // A write value is a write for a data symbol, and the arguments of a call for a server function: allowed only
    // for the query functions, whose arguments only select what they return, and for the engineering commands that
    // only ask the designer for the page.
    if (hasOwn(command, 'writeValue') && (data || queryFunctions[name] !== true) && !(event && event.allowed)) {
      return {
        kind: data ? 'write' : event ? 'engineeringCommand' : 'functionCall',
        symbol: symbol,
        value: summarize(command.writeValue),
        detail: event ? 'designer command ' + cut(event.refused, 60) : undefined,
      };
    }
    var options = own(command, 'commandOptions');
    if (options !== undefined) {
      if (!isArray(options)) return { kind: 'commandOption', symbol: symbol, detail: 'commandOptions is not a list' };
      for (var i = 0; i < options.length; i++) {
        if (typeof options[i] !== 'string' || readOptions[options[i]] !== true)
          return { kind: 'commandOption', symbol: symbol, detail: 'command option ' + cut(options[i], 60) };
      }
    }
    if (data || readOnlyFunctions[name] === true || queryFunctions[name] === true || (event && event.allowed)) return null;
    return { kind: 'functionCall', symbol: symbol };
  }

  // In designer mode (engineering.html) the page talks to the IDE designer through server events: it creates
  // TcHmiSrv/ENGINEERING_FRAMEWORK_COMMAND events whose payload is {command:{name:...}} or, batched,
  // {commands:[{name:...}, ...]}, and the designer answers with ENGINEERING_CREATOR_COMMAND events. Returns null
  // for any other command, else { allowed, refused } where refused names the first command not on the list.
  function engineeringEvent(command, symbol) {
    var rule = engineeringRule;
    if (!rule || symbol !== rule.symbol) return null;
    var value = own(command, 'writeValue');
    if (own(value, 'domain') !== rule.domain || own(value, 'name') !== rule.name) return null;
    var payload = own(value, 'payload');
    var batch = own(payload, 'commands');
    var single = own(payload, 'command');
    var list = isArray(batch) ? batch : single !== undefined ? [single] : [];
    if (list.length === 0) return { allowed: false, refused: '(none)' };
    for (var i = 0; i < list.length; i++) {
      var n = own(list[i], 'name');
      if (typeof n !== 'string' || engineeringCommands[n] !== true) return { allowed: false, refused: typeof n === 'string' ? n : '(unnamed)' };
    }
    return { allowed: true, refused: null };
  }

  // Classifies a frame. Returns { request, reasons } where reasons is empty for a frame that may pass.
  function classifyFrame(data) {
    if (typeof data !== 'string') return { request: null, reasons: [{ kind: 'binary', detail: 'binary frame' }] };
    var request;
    try { request = nativeParse(data); } catch (e) { return { request: null, reasons: [{ kind: 'malformed', detail: 'frame is not JSON' }] }; }
    if (request === null || typeof request !== 'object' || isArray(request))
      return { request: null, reasons: [{ kind: 'malformed', detail: 'frame is not a JSON object' }] };
    // Duplicate keys, whitespace or escapes the framework never writes: the server's parser could keep a different
    // duplicate than JSON.parse did, so only the exact JSON.stringify form of what the guard read may pass.
    var canonical;
    try { canonical = nativeStringify(request); } catch (e) { canonical = null; }
    if (canonical !== data) return { request: request, reasons: [{ kind: 'malformed', detail: 'frame is not plain JSON.stringify output' }] };
    var odd = oddField(request, requestFields);
    if (odd !== null) return { request: request, reasons: [{ kind: 'malformed', detail: 'request field ' + cut(odd, 60) }] };
    var type = own(request, 'requestType');
    if (typeof type !== 'string' || requestTypes[type] !== true)
      return { request: request, reasons: [{ kind: 'requestType', detail: 'request type ' + cut(type, 60) }] };
    var commands = own(request, 'commands');
    if (!isArray(commands)) return { request: request, reasons: [{ kind: 'malformed', detail: 'request has no command list' }] };
    var reasons = newList();
    for (var i = 0; i < commands.length; i++) {
      var reason = classifyCommand(commands[i]);
      if (reason) push(reasons, reason);
    }
    return { request: request, reasons: reasons };
  }

  function record(fields) {
    var e = entry(fields);
    e.time = dateNow();
    e.passed = monitor;
    if (!add(blocked, e)) counters.dropped++;
  }

  // ---- WebSocket ---------------------------------------------------------------------------------------------
  var NativeWebSocket = window.WebSocket;
  var nativeSend = NativeWebSocket && NativeWebSocket.prototype.send;
  var socketReadyState = NativeWebSocket ? getter(NativeWebSocket.prototype, 'readyState') : null;
  var socketUrl = NativeWebSocket ? getter(NativeWebSocket.prototype, 'url') : null;

  // The previewed page's server: the top-level document's origin (a frame's own origin may be about:blank's or
  // another server's). Null when it is opaque, in which case no socket may open.
  var serverScheme = null;
  var serverHost = null;
  try {
    var ancestors = location.ancestorOrigins;
    var topOrigin = ancestors && ancestors.length > 0 ? ancestors[ancestors.length - 1] : window.origin;
    if (topOrigin && topOrigin !== 'null') {
      var topUrl = new NativeURL(topOrigin);
      var topProtocol = urlProtocol(topUrl);
      if (topProtocol === 'http:' || topProtocol === 'https:') {
        serverScheme = topProtocol === 'https:' ? 'wss:' : 'ws:';
        serverHost = urlHost(topUrl);
      }
    }
  } catch (e) { }

  // The answer TcHmi gets for a dropped request: the server's own error shape, one error per command, so the
  // request's callback runs with an error instead of waiting for a response that never comes.
  function answer(socket, request) {
    var id = own(request, 'id');
    if (id === undefined || id === null) return;
    // 257 is the server's generic HMI_E_FAIL: the framework treats it as a plain failure (unlike, say, 4096, which reloads the page).
    var error = { code: 257, message: 'BLOCKED_BY_PREVIEW_GUARD', reason: 'The TwinCAT MCP preview write guard did not send this request to the server.' };
    var commands = own(request, 'commands');
    var out = [];
    if (isArray(commands)) {
      for (var i = 0; i < commands.length; i++) {
        var symbol = own(commands[i], 'symbol');
        var c = { symbol: typeof symbol === 'string' ? symbol : '', error: error };
        var customer = own(commands[i], 'customerData');
        if (customer !== undefined) c.customerData = customer;
        out[i] = c;
      }
    }
    var response = { requestType: own(request, 'requestType'), id: id, commands: out, error: error };
    var json;
    try { json = nativeStringify(response); } catch (e) { return; }
    var origin = serverScheme && serverHost ? serverScheme + '//' + serverHost : '';
    nativeSetTimeout(function () {
      try {
        if (socketReadyState(socket) !== 1) return;
        var init = create(null);
        init.data = json;
        init.origin = origin;
        nativeDispatch(socket, new NativeMessageEvent('message', init));
      } catch (e) { }
    }, 0);
  }

  function guardedSend(data) {
    var state;
    try { state = socketReadyState(this); } catch (e) { state = -1; }
    // Native send throws for a non-socket or while connecting, and discards frames once closing; keep all three.
    if (state !== 1) return apply(nativeSend, this, [data]);
    var result;
    try {
      result = classifyFrame(data);
    } catch (e) {
      result = { request: null, reasons: [{ kind: 'malformed', detail: 'frame could not be checked' }] };
    }
    var pass = result.reasons.length === 0;
    if (config.recordFrames)
      add(frames, entry({ sent: true, passed: pass || monitor, data: cut(typeof data === 'string' ? data : '[binary]', 4000), time: dateNow() }));
    if (pass) {
      counters.allowed++;
      return apply(nativeSend, this, [data]);
    }
    counters.blocked++;
    var request = result.request;
    var type = own(request, 'requestType');
    var id = own(request, 'id');
    for (var i = 0; i < result.reasons.length; i++) {
      var r = result.reasons[i];
      record({
        channel: 'websocket',
        kind: r.kind,
        symbol: r.symbol !== undefined ? cut(r.symbol, 300) : null,
        requestType: typeof type === 'string' ? cut(type, 60) : null,
        requestId: typeof id === 'number' || typeof id === 'string' ? (typeof id === 'string' ? cut(id, 60) : id) : null,
        value: r.value !== undefined ? r.value : null,
        detail: r.detail !== undefined ? r.detail : null,
      });
    }
    if (monitor) return apply(nativeSend, this, [data]);
    answer(this, request);
  }

  function refuse(message) {
    return NativeDOMException ? new NativeDOMException(message, 'SecurityError') : new NativeTypeError(message);
  }

  if (NativeWebSocket && nativeSend && socketReadyState) {
    lock(NativeWebSocket.prototype, 'send', guardedSend);

    // Same host and port as the previewed page, whatever the URL says. TcHmi builds the socket URL from the port in
    // engineering.html, which goes stale when the IDE moves the server; the page itself was served by the right one.
    // The new URL is built from captured getters, so the page cannot make another server look like this one.
    var fixUrl = function (url) {
      if (!serverHost) throw refuse('The TwinCAT MCP preview write guard allows sockets only to the previewed page\'s server.');
      var u = new NativeURL(text(url), location.href);
      var protocol = urlProtocol(u);
      var host = urlHost(u);
      var to = serverScheme + '//' + serverHost;
      if ((protocol !== serverScheme || host !== serverHost) && redirects.count < maxRecords)
        add(redirects, entry({ from: cut(protocol + '//' + host, 200), to: to, time: dateNow() }));
      return to + urlPathname(u) + urlSearch(u);
    };
    var GuardedWebSocket = new NativeProxy(NativeWebSocket, {
      construct: function (target, args, newTarget) {
        var list = newList();
        for (var i = 0; i < args.length; i++) push(list, args[i]);
        // The URL is converted once, here; the native constructor only ever sees the fixed string.
        var url = list.length > 0 ? (typeof list[0] === 'string' ? list[0] : StringOf(list[0])) : undefined;
        if (list.length === 0) push(list, undefined);
        list[0] = fixUrl(url);
        return reflectConstruct(target, list, newTarget === GuardedWebSocket ? target : newTarget);
      },
    });
    lock(window, 'WebSocket', GuardedWebSocket);
    // socket.constructor and WebSocket.prototype.constructor would otherwise hand out the unwrapped constructor.
    lock(NativeWebSocket.prototype, 'constructor', GuardedWebSocket);
  }

  // Socket APIs the guard does not wrap. TcHmi uses none of them.
  if (hasOwn(window, 'WebSocketStream')) lock(window, 'WebSocketStream', undefined);
  if (hasOwn(window, 'WebTransport')) lock(window, 'WebTransport', undefined);
  // A service worker outlives the page, runs no init script and can open its own sockets.
  if (window.ServiceWorkerContainer && ServiceWorkerContainer.prototype.register) {
    lock(ServiceWorkerContainer.prototype, 'register', function () {
      recordOther('window', 'serviceWorker', 'navigator.serviceWorker.register');
      return promiseReject(refuse('Service workers are disabled in the TwinCAT MCP preview.'));
    });
  }

  // ---- HTTP, forms and new windows ---------------------------------------------------------------------------
  function recordOther(channel, kind, detail) {
    counters.blocked++;
    record({ channel: channel, kind: kind, symbol: null, requestType: null, requestId: null, value: null, detail: detail });
  }

  function recordHttp(method, url) {
    recordOther('http', 'httpMethod', cut(method, 20) + ' ' + cut(url, 300));
  }

  if (window.XMLHttpRequest) {
    var xhrProto = XMLHttpRequest.prototype;
    var nativeOpen = xhrProto.open;
    // The method is checked at open, where it is converted to text once and only that text reaches the native
    // open. A refused request is opened on a URL that fails without touching the network, so send fails natively
    // whichever window's send the page calls.
    lock(xhrProto, 'open', function open(method, url) {
      var args = newList();
      for (var i = 0; i < arguments.length; i++) push(args, arguments[i]);
      var m = typeof method === 'string' ? method : StringOf(method);
      var u = typeof url === 'string' ? url : StringOf(url);
      args[0] = m;
      args[1] = u;
      if (readMethods[strToUpper(m)] !== true) {
        recordHttp(strToUpper(m), u);
        if (!monitor) {
          args[0] = 'GET';
          args[1] = 'blob:null/tcmcp-preview-guard-refused';
        }
      }
      return apply(nativeOpen, this, args);
    });
  }

  if (window.fetch && window.Request) {
    var nativeFetch = window.fetch;
    var NativeRequest = window.Request;
    var requestMethod = getter(NativeRequest.prototype, 'method');
    var requestUrl = getter(NativeRequest.prototype, 'url');
    // The arguments are read once, into a native Request, and that Request is what is checked and fetched.
    lock(window, 'fetch', function fetch(input, init) {
      var request;
      try {
        request = arguments.length > 1 ? new NativeRequest(input, init) : new NativeRequest(input);
      } catch (e) {
        return promiseReject(e);
      }
      var method = strToUpper(requestMethod(request));
      if (readMethods[method] !== true) {
        recordHttp(method, requestUrl(request));
        if (!monitor) return promiseReject(new NativeTypeError('Blocked by the TwinCAT MCP preview write guard.'));
      }
      return apply(nativeFetch, window, [request]);
    });
  }

  if (window.Navigator && Navigator.prototype.sendBeacon) {
    var nativeBeacon = Navigator.prototype.sendBeacon;
    lock(Navigator.prototype, 'sendBeacon', function sendBeacon(url) {
      recordHttp('POST', text(url));
      return monitor ? apply(nativeBeacon, this, arguments) : false;
    });
  }

  // A new window is a new tab without the guard. Nothing in a preview needs one.
  var nativeWindowOpen = window.open;
  lock(window, 'open', function open(url) {
    recordOther('window', 'popup', 'window.open ' + cut(url, 300));
    return monitor ? apply(nativeWindowOpen, window, arguments) : null;
  });

  function baseTarget() {
    try {
      var base = querySelector(document, 'base[target]');
      return base ? getAttribute(base, 'target') : null;
    } catch (e) { return null; }
  }

  // True when a link or form target names a browsing context other than this frame or its ancestors.
  function opensWindow(target) {
    if (target === null || target === undefined || target === '') target = baseTarget();
    if (target === null || target === undefined || target === '') return false;
    var t = strToLower(target);
    return t !== '_self' && t !== '_parent' && t !== '_top';
  }

  // Forms: a POST is a write, and a form aimed at a new window leaves the guarded tab.
  function formVerdict(form, submitter) {
    var method = (submitter && getAttribute(submitter, 'formmethod')) || getAttribute(form, 'method') || 'get';
    var target = (submitter && getAttribute(submitter, 'formtarget')) || getAttribute(form, 'target');
    var action = (submitter && getAttribute(submitter, 'formaction')) || getAttribute(form, 'action') || '';
    if (strToLower(method) === 'post') return { channel: 'http', kind: 'httpMethod', detail: 'POST ' + cut(action, 300) + ' (form)' };
    if (opensWindow(target)) return { channel: 'window', kind: 'popup', detail: 'form ' + cut(action, 300) };
    return null;
  }

  var buttonForm = getter(window.HTMLButtonElement && HTMLButtonElement.prototype, 'form');
  var inputForm = getter(window.HTMLInputElement && HTMLInputElement.prototype, 'form');

  // The form a click on element would submit, or null.
  function submittedForm(element, tag) {
    var type = strToLower(getAttribute(element, 'type') || (tag === 'BUTTON' ? 'submit' : 'text'));
    if (tag === 'BUTTON' && type === 'submit' && buttonForm) return buttonForm(element);
    if (tag === 'INPUT' && (type === 'submit' || type === 'image') && inputForm) return inputForm(element);
    return null;
  }

  function stop(event, verdict) {
    recordOther(verdict.channel, verdict.kind, verdict.detail);
    if (!monitor) { preventDefault(event); stopImmediate(event); }
  }

  // Clicks: a.click() opens a target="_blank" link without any user input in a headless tab, and a click on a
  // submit button submits its form even inside a shadow root, whose submit event never reaches the window.
  function onClick(event) {
    try {
      var path = composedPath(event);
      for (var i = 0; i < path.length; i++) {
        var tag;
        try { tag = strToUpper(elementTagName(path[i])); } catch (e) { continue; }
        if (tag === 'A' || tag === 'AREA') {
          if (getAttribute(path[i], 'href') !== null && opensWindow(getAttribute(path[i], 'target')))
            stop(event, { channel: 'window', kind: 'popup', detail: 'link ' + cut(getAttribute(path[i], 'href'), 300) });
          return;
        }
        if (tag === 'BUTTON' || tag === 'INPUT') {
          var form = submittedForm(path[i], tag);
          var verdict = form ? formVerdict(form, path[i]) : null;
          if (verdict) stop(event, verdict);
          return;
        }
      }
    } catch (e) { }
  }

  function onSubmit(event) {
    try {
      var path = composedPath(event);
      var verdict = formVerdict(path.length > 0 ? path[0] : null, submitEventSubmitter ? submitEventSubmitter(event) : null);
      if (verdict) stop(event, verdict);
    } catch (e) { }
  }

  // The window sees neither the inside of a closed shadow root (composedPath hides it) nor a submit event from a
  // shadow root (it is not composed), so every shadow root the page attaches gets the same listeners.
  function watch(target) {
    if (!elementTagName || !getAttribute) return;
    nativeAddListener(target, 'click', onClick, true);
    nativeAddListener(target, 'submit', onSubmit, true);
  }
  watch(window);
  if (window.Element && Element.prototype.attachShadow) {
    var nativeAttachShadow = Element.prototype.attachShadow;
    lock(Element.prototype, 'attachShadow', function attachShadow() {
      var root = apply(nativeAttachShadow, this, arguments);
      try { watch(root); } catch (e) { }
      return root;
    });
  }

  if (getAttribute && window.HTMLFormElement) {
    // form.submit() fires no submit event, and form.requestSubmit() fires one that stays inside a shadow root.
    var formProto = HTMLFormElement.prototype;
    var wrapSubmit = function (name) {
      var native = formProto[name];
      if (typeof native !== 'function') return;
      lock(formProto, name, function (submitter) {
        var verdict;
        try { verdict = formVerdict(this, name === 'requestSubmit' && submitter ? submitter : null); } catch (e) { verdict = null; }
        if (verdict) {
          recordOther(verdict.channel, verdict.kind, verdict.detail);
          if (!monitor) return undefined;
        }
        return apply(native, this, arguments);
      });
    };
    wrapSubmit('submit');
    wrapSubmit('requestSubmit');
  }
})();
