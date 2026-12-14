// Trusted bootstrap bundled with the executable. The host calls below exchange strings only.
var module = { exports: {} }, exports = module.exports;
const console = Object.freeze({ log(){}, warn(){}, error(){}, debug(){}, info(){}, trace(){} });
const __widgetBridge = ((send, parseDom, initial) => {
    const reserved = new Set(Object.getOwnPropertyNames(globalThis));
    const forbidden = new Set(["constructor", "__proto__", "prototype", "eval", "Function", "Widget", "fetch"]);
    const store = new Map(JSON.parse(initial || "[]"));
    const lookup = name => {
        if (typeof name !== "string" || name.length > 100) return;
        const path = name.split(".");
        if (path.length > 6 || reserved.has(path[0])) return;
        let owner, value = globalThis;
        if (!Object.hasOwn(value, path[0]) && module?.exports && typeof module.exports === "object")
            value = module.exports;
        for (const key of path) {
            if (!key || forbidden.has(key) || key.startsWith("__") || !value) return;
            owner = value;
            value = Object.getOwnPropertyDescriptor(owner, key)?.value;
        }
        if (typeof value === "function") return value.bind(owner);
    };

    function request(url, options = {}, content, fetchMode = false) {
        options ??= {};
        let method = String(options?.method || (content === undefined ? "GET" : "POST")).toUpperCase();
        if (method !== "GET" && method !== "POST") throw Error("Unsupported method");
        const pairs = Object.entries(options?.params || {}).filter(([k, v]) => v != null)
            .map(([k, v]) => encodeURIComponent(k) + "=" + encodeURIComponent(v));
        url = String(url).split("#")[0];
        const form = method === "POST" && content == null && pairs.length && !fetchMode;
        if (form) content = pairs.join("&");
        else if (pairs.length) url += (url.includes("?") ? "&" : "?") + pairs.join("&");
        const body = method === "POST" ? (typeof content === "string" ? content : JSON.stringify(content ?? {})) : undefined;
        const headers = form ? {...options.headers, "Content-Type":"application/x-www-form-urlencoded"} : options.headers;
        const base64 = options.base64Data === true;
        const decode = !base64 && options.decodable !== false && options.responseType !== "text";
        const r = JSON.parse(send(JSON.stringify({url, headers, body, base64, decode, timeout:options.timeout,
            redirects: options.followRedirects !== false && options.allowRedirects !== false})));
        if (!r) throw Error("Request denied");
        let data = r.text;
        if (decode) { try { data = JSON.parse(data); } catch {} }
        const result = { data, status:r.statusCode, statusCode:r.statusCode, ok:r.statusCode >= 200 && r.statusCode < 300,
            headers:r.headers || {}, url };
        if (!result.ok && !fetchMode) {
            const error = new Error("HTTP " + result.status);
            error.response = result;
            throw error;
        }
        return result;
    }

    const handles = new WeakMap();
    const dom = (op, node, value = "") =>
        JSON.parse(parseDom(JSON.stringify([op, typeof node === "object" ? handles.get(node) : node, value])));
    const element = index => {
        const node = dom("node", index) || {};
        node.attrs = node.attributes || {};
        node.classes = (node.className || "").split(/\s+/).filter(Boolean);
        Object.defineProperties(node, {
            html: {get: () => dom("html", index)},
            outerHtml: {get: () => dom("outer", index)},
            text: {get: () => dom("text", index)}
        });
        handles.set(node, index);
        return node;
    };
    const select = (node, query) => (dom("select", node, query) || []).map(element);
    const html = {
        load(markup) {
            const document = dom("parse", 0, String(markup));
            function wrap(values) {
                const items = values.slice(0, 500);
                const match = (x, i, selector) => typeof selector === "string"
                    ? dom("matches", x, selector) === true : !!selector.call(x, i, x);
                const relative = (op, selector = "") => {
                    const nodes = items.map(x => dom(op, x, selector)).filter(Number.isInteger).map(element);
                    return wrap(op === "closest" || !selector ? nodes : nodes.filter((x, i) => match(x, i, selector)));
                };
                const result = {
                    length: items.length,
                    get: n => n === undefined ? items.slice() : items.at(n),
                    toArray: () => items.slice(),
                    slice: (a, b) => wrap(items.slice(a, b)),
                    eq: n => wrap(items.at(n) == null ? [] : [items.at(n)]),
                    first: () => result.eq(0), last: () => result.eq(-1),
                    text: () => items.map(x => x?.text || "").join(""),
                    html: () => items[0]?.html ?? null,
                    attr: key => key === undefined ? items[0]?.attrs : items[0]?.attrs?.[key],
                    data: key => items[0]?.attrs?.["data-" + String(key).replace(/[A-Z]/g, s => "-" + s.toLowerCase())],
                    val: () => items[0]?.attrs?.value ?? items[0]?.text,
                    hasClass: name => items.some(x => x.classes?.includes(name)),
                    find: selector => wrap(items.flatMap(x => select(x, selector))),
                    children: (selector = "*") => result.find(":scope > " + selector),
                    parent: selector => relative("parent", selector),
                    next: selector => relative("next", selector),
                    prev: selector => relative("prev", selector),
                    closest: selector => relative("closest", selector),
                    remove() { for (const x of items) dom("detach", x); return result; },
                    is: selector => items.some((x, i) => match(x, i, selector)),
                    each(callback) {
                        for (let i = 0; i < items.length; i++) if (callback.call(items[i], i, items[i]) === false) break;
                        return result;
                    },
                    map: callback => wrap(items.flatMap((x, i) => callback.call(x, i, x)).filter(x => x != null)),
                    filter: callback => wrap(items.filter((x, i) => match(x, i, callback))),
                    not: callback => wrap(items.filter((x, i) => !match(x, i, callback))),
                    [Symbol.iterator]: () => items[Symbol.iterator]()
                };
                items.forEach((x, i) => result[i] = x);
                return result;
            }
            const $ = (q, context) => typeof q === "string" ? wrap(select(context?.get?.(0) || context || document, q))
                : q?.toArray ? q : wrap(q == null ? [] : Array.isArray(q) ? q : [q]);
            $.html = x => x?.outerHtml ?? x?.get?.(0)?.outerHtml ?? String(markup);
            return $;
        }
    };
    const get = (key, fallback) => store.has(String(key)) ? store.get(String(key)) : fallback;
    const save = (key, value) => {
        if (key.length > 256 || (!store.has(key) && store.size >= 128)) throw Error("Too many keys");
        store.set(key, value);
    };
    // Preserve the namespace API without exposing values to a different component.
    const scoped = (ns, key) => "\u0000" + JSON.stringify([String(ns), String(key)]);
    function translate(text) {
        const metadata = typeof WidgetMetadata === "undefined" ? module?.exports?.WidgetMetadata : WidgetMetadata;
        const dictionary = metadata?.i18n;
        if (typeof text !== "string" || !dictionary) return text;
        const languages = Object.keys(dictionary);
        for (const code of ["zh-cn", "zh-hans-cn", "zh-hans", "zh"]) {
            const language = languages.find(k => k.toLowerCase().replace(/_/g, "-") === code);
            if (language && Object.hasOwn(dictionary[language] || {}, text)) {
                const translated = dictionary[language][text];
                if (typeof translated === "string" && translated) return translated;
            }
        }
        return text;
    }
    const Widget = Object.freeze({
        http: {
            get: async (url, opts) => request(url, opts),
            post: async (url, data, opts) => request(url, {...opts, method:"POST"}, data),
            request: async (opts, options) => typeof opts === "string"
                ? request(opts, options, options?.data ?? options?.body)
                : request(opts.url, opts, opts.data ?? opts.body)
        },
        tmdb: {
            async get(path, opts = {}) {
                const params = {...opts.params};
                if (opts.apiKey) params.api_key = opts.apiKey;
                const base = (opts.baseUrl || "https://api.themoviedb.org/3").replace(/\/+$/, "");
                const result = request(base + "/" + String(path).replace(/^\/+/, ""), {...opts, params});
                if (!result.ok) throw Error("TMDB unavailable");
                return result.data;
            }
        },
        dom: {
            parse: value => dom("parse", 0, String(value)), select,
            text: node => dom("text", node), attr: (node, key) => dom("attr", node, key),
            html: node => dom("html", node), remove: node => dom("remove", node)
        },
        html,
        storage: {
            get, getAsync: async (k, fallback) => get(k, fallback),
            set: (k, v) => save(String(k), v),
            keys: () => Array.from(store.keys()).filter(k => !k.startsWith("\u0000")),
            remove: k => store.delete(String(k)), clear: () => store.clear()
        },
        sharedCache: {
            get: (ns, key) => get(scoped(ns, key), null),
            set: (ns, key, value) => value == null ? store.delete(scoped(ns, key)) : save(scoped(ns, key), value),
            remove: (ns, key) => store.delete(scoped(ns, key))
        },
        i18n: translate
    });
    return Object.freeze({
        Widget,
        async fetch(url, options = {}) {
            const response = request(url, {...options, responseType:"text"}, options.body, true);
            return {...response, text:async () => response.data, json:async () => JSON.parse(response.data)};
        },
        info(m) {
            const modules = Array.isArray(m.modules) ? m.modules.slice() : [];
            if (m.search?.functionName) modules.push({...m.search, type:"search", title:m.search.title || "搜索"});
            const localize = item => item && typeof item === "object"
                ? {...item, title: translate(item.title), name: translate(item.name), description: translate(item.description)} : item;
            const options = list => Array.isArray(list) ? list.map(x => typeof x !== "object" ? {title:translate(x),value:x} :
                {...x, title: translate(x?.title || x?.label || x?.name)}) : list;
            const fields = list => Array.isArray(list) ? list.map(p => ({...p, title:translate(p?.title), label:translate(p?.label),
                enumOptions:options(p?.enumOptions), enumValues:options(p?.enumValues), placeholders:options(p?.placeholders)})) : list;
            return JSON.stringify({...localize(m), globalParams:fields(m.globalParams),
                modules:modules.filter(x => x && lookup(x.functionName) &&
                    !["stream","subtitle","danmu","danmaku"].includes(String(x.type).toLowerCase()))
                    .map(x => ({...localize(x), type:String(x.type || "").toLowerCase(), params:fields(x.params)}))});
        },
        async run(name, parameters) {
            const fn = lookup(name);
            if (!fn) throw Error("No data source");
            const value = await fn(JSON.parse(parameters));
            const rows = Array.isArray(value) ? value : (value?.items ?? value?.list ?? value?.results ??
                value?.data?.items ?? value?.data?.list ?? value?.data?.results ?? value?.data);
            if (!Array.isArray(rows)) throw Error("Invalid result");
            return JSON.stringify({ rows: rows.slice(0, 150), storage: JSON.stringify(Array.from(store)) });
        }
    });
})(__request, __dom, __storage);
delete globalThis.__request;
delete globalThis.__dom;
delete globalThis.__storage;
const Widget = __widgetBridge.Widget;
const fetch = __widgetBridge.fetch;
