#!/usr/bin/env bash

# Every pod of zinc must carry the annotation drop_log: 'true' on every landscape: the app sends its logs itself, and
# the console holds text that is not in them. Renders the charts of this repository only, so it needs no network.

set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "${work}"' EXIT

cp -r "${root}/infra" "${work}/infra"
cd "${work}/infra/root_chart"
rm -rf Chart.lock charts
yq -i '.dependencies |= map(select(.repository | test("^file://")))' Chart.yaml
helm dependency build >/dev/null

failed=0
for values in values.*.yaml; do
  helm template zinc . -f "${values}" --set api.enabled=true --set migration.enabled=true >"${work}/out.yaml"
  # kind/name=value of each workload that has a pod
  pods="$(yq -N 'select(.spec.template.spec.containers) | .kind + "/" + .metadata.name + "=" + (.spec.template.metadata.annotations.drop_log // "missing") + ":" + ((.spec.template.metadata.annotations.drop_log // 0) | tag)' "${work}/out.yaml")"
  for kind in Deployment Job; do
    if ! grep -q "^${kind}/" <<<"${pods}"; then
      echo "❌ ${values}: no ${kind} is rendered, so nothing is checked"
      failed=1
    fi
  done
  while read -r pod; do
    if [ "${pod#*=}" = 'true:!!str' ]; then
      echo "✅ ${values}: ${pod%%=*}"
    else
      echo "❌ ${values}: ${pod%%=*} needs the pod annotation drop_log: 'true', has ${pod#*=}"
      failed=1
    fi
  done <<<"${pods}"
done

exit "${failed}"
