#! /bin/sh
set -eu
rm -f .git/hooks/*
# no "|| true": a failed release (e.g. the helm chart push in publish.sh) must fail this job,
# or the job shows green while no tag, GitHub release or chart exists
sg release -i npm
