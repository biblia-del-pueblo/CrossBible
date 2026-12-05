// Cloudflare Worker: CORS proxy for CrossBible running as WebAssembly in the browser.
// crosswire.org and ebible.org send no Access-Control-Allow-Origin, so the browser blocks them.
// Usage: GET https://<worker>/?url=<encoded https://crosswire.org/...>   (Range requests are forwarded)
// Deploy: `npx wrangler deploy worker.js --name crossbible-proxy --compatibility-date 2025-01-01`
// then set Download.CorsProxyUrl to the worker address.

const ALLOWED_HOSTS = ["crosswire.org", "ebible.org"];
// Restrict to your own site(s) to stop others from using the proxy; ["*"] allows every origin.
const ALLOWED_ORIGINS = ["*"];

function corsHeaders(request) {
  const origin = request.headers.get("Origin") || "";
  const allowed = ALLOWED_ORIGINS.includes("*") ? "*" : (ALLOWED_ORIGINS.includes(origin) ? origin : "null");
  return {
    "Access-Control-Allow-Origin": allowed,
    "Access-Control-Allow-Methods": "GET, HEAD, OPTIONS",
    "Access-Control-Allow-Headers": "Range, Content-Type",
    "Access-Control-Expose-Headers": "Content-Length, Content-Range, Accept-Ranges, Content-Type",
    "Access-Control-Max-Age": "86400",
    "Vary": "Origin",
  };
}

function isAllowedHost(host) {
  return ALLOWED_HOSTS.some(h => host === h || host.endsWith("." + h));
}

export default {
  async fetch(request) {
    const cors = corsHeaders(request);
    if (request.method === "OPTIONS") return new Response(null, { status: 204, headers: cors });
    if (request.method !== "GET" && request.method !== "HEAD") return new Response("Method not allowed", { status: 405, headers: cors });

    let target;
    try { target = new URL(new URL(request.url).searchParams.get("url")); }
    catch { return new Response("Missing or invalid url parameter", { status: 400, headers: cors }); }
    if (target.protocol !== "https:" || !isAllowedHost(target.hostname))
      return new Response("Host not allowed", { status: 403, headers: cors });

    const headers = new Headers();
    const range = request.headers.get("Range");
    if (range) headers.set("Range", range);

    // Redirects are followed here, but only to allowed hosts, so the proxy cannot be used as an open relay.
    let response, url = target;
    for (let i = 0; i < 5; i++) {
      response = await fetch(url, { method: request.method, headers, redirect: "manual" });
      const location = response.headers.get("Location");
      if (response.status < 300 || response.status >= 400 || !location) break;
      url = new URL(location, url);
      if (url.protocol !== "https:" || !isAllowedHost(url.hostname))
        return new Response("Redirect to a host that is not allowed", { status: 403, headers: cors });
    }

    const out = new Headers(response.headers);
    for (const [k, v] of Object.entries(cors)) out.set(k, v);
    return new Response(response.body, { status: response.status, statusText: response.statusText, headers: out });
  },
};
