#!/usr/bin/env bash
# Marks a deploy on this branch's shop dashboard: a region annotation from the start of
# the workflow run to now on <namespace>-shop-overview, tags deploy, <namespace> and
# version:<short sha>. The text is neutral (which commit, where, by which run), never why
# and never which services: participants are org Admins, so every participant's agent
# reads every shop's annotations through Grafana MCP, and the services another shop
# rebuilt say what its owner fixed (owner decision 2026-12-23: no service names). Grafana down,
# a missing dashboard or any other failure is a warning, never a failed deploy.
#
# Usage: deploy/annotate.sh
# Env: GRAFANA_URL, GRAFANA_TOKEN (Edit on this branch's folder: annotations on its
#      dashboards), NAMESPACE, RUN_STARTED_MS (epoch ms), GIT_SHA, GITHUB_SERVER_URL,
#      GITHUB_REPOSITORY, GITHUB_RUN_ID.
set -uo pipefail
warn() { echo "::warning::Grafana annotation not created: $*"; exit 0; }
for v in GRAFANA_URL GRAFANA_TOKEN NAMESPACE RUN_STARTED_MS GIT_SHA; do
    [ -n "${!v:-}" ] || warn "$v not set"
done
run_url="${GITHUB_SERVER_URL:-https://github.com}/${GITHUB_REPOSITORY:-}/actions/runs/${GITHUB_RUN_ID:-}"
sha="${GIT_SHA:0:7}"

tags=("deploy" "$NAMESPACE" "version:$sha")
text="deploy $NAMESPACE $sha — <a href=\"$run_url\">run</a>"

body=$(jq -cn --arg uid "$NAMESPACE-shop-overview" --argjson t "$RUN_STARTED_MS" \
    --argjson e "$(date +%s%3N)" --arg text "$text" --args '{
      dashboardUID: $uid, time: $t, timeEnd: $e, text: $text, tags: $ARGS.positional}' "${tags[@]}") ||
    warn "could not build the request"
out=$(mktemp)
code=$(curl -sS --max-time 30 -o "$out" -w '%{http_code}' -X POST "${GRAFANA_URL%/}/api/annotations" \
    -H "Authorization: Bearer $GRAFANA_TOKEN" -H 'Content-Type: application/json' -d "$body")
if [ "$code" = "200" ]; then
    echo "annotation $(jq -r .id "$out"): $text"
else
    warn "HTTP ${code:-000}: $(head -c 300 "$out" 2>/dev/null)"
fi
