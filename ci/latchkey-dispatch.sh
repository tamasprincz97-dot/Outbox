#!/usr/bin/env bash
# Starts a Latchkey CI workflow through Latchkey's MCP endpoint (the run_workflow tool), so a GitHub Actions job can
# start the measurement workflows that stay on Latchkey. Usage: ci/latchkey-dispatch.sh <workflow.yml> <ref> [inputs-json]
# Needs LATCHKEY_API_KEY: a Latchkey API key with the scope to dispatch workflows.
# shortcut: speaks MCP's JSON-RPC over HTTP by hand because Latchkey documents no REST dispatch endpoint; switch to that
# endpoint if Latchkey publishes one.
set -euo pipefail
workflow="${1:?Usage: ci/latchkey-dispatch.sh <workflow.yml> <ref> [inputs-json]}"
ref="${2:?Usage: ci/latchkey-dispatch.sh <workflow.yml> <ref> [inputs-json]}"
inputs="${3:-}"; [[ -n "$inputs" ]] || inputs='{}'
: "${LATCHKEY_API_KEY:?Set the LATCHKEY_API_KEY secret}"
url="${LATCHKEY_MCP_URL:-https://latchkey.dev/mcp}"
headers=$(mktemp)
trap 'rm -f "$headers"' EXIT

post() { # body [session-id]; prints the response body, the headers go to $headers
  local args=(-sS --fail-with-body -X POST "$url" -D "$headers"
    -H "Authorization: Bearer $LATCHKEY_API_KEY"
    -H 'Content-Type: application/json' -H 'Accept: application/json, text/event-stream')
  [[ -n "${2:-}" ]] && args+=(-H "Mcp-Session-Id: $2")
  curl "${args[@]}" --data "$1"
}

post '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"github-actions","version":"1"}}}' > /dev/null
session=$(tr -d '\r' < "$headers" | sed -n 's/^[Mm]cp-[Ss]ession-[Ii]d: *//p')
post '{"jsonrpc":"2.0","method":"notifications/initialized"}' "$session" > /dev/null

call=$(jq -cn --arg w "$workflow" --arg r "$ref" --argjson i "$inputs" \
  '{jsonrpc:"2.0",id:2,method:"tools/call",params:{name:"run_workflow",arguments:{workflow:$w,ref:$r,inputs:$i}}}')
response=$(post "$call" "$session")
# A streamed answer arrives as SSE `data:` lines; a plain one is the JSON itself.
result=$(sed -n 's/^data: //p' <<< "$response"); result=${result:-$response}
echo "$result" | jq -r '.result.content[]?.text // .error.message // .'
# A tool failure is a result with isError, not an HTTP error.
jq -e '(.error == null) and (.result.isError != true)' <<< "$result" > /dev/null
