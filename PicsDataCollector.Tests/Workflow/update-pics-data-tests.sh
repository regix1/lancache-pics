#!/usr/bin/env bash
# Runs the job in .github/workflows/update-pics-data.yml step by step, the way the hosted runner does
# (if conditions, step outcomes, ${{ }} expressions, GITHUB_OUTPUT, GITHUB_ENV, GITHUB_STEP_SUMMARY),
# with fake `gh`, `dotnet` and `timeout` commands and fixed maps, then checks what a person or the next run sees.
# Needs bash, jq, awk, tar and timeout, as on ubuntu-latest.
# Usage: bash PicsDataCollector.Tests/Workflow/update-pics-data-tests.sh [test name ...]
# Exit code: 0 every test passed, 1 a test failed, 2 the runner met something it does not emulate.
set -uo pipefail

TEST_FILE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")"
REPO_ROOT="$(cd "$(dirname "$TEST_FILE")/../.." && pwd)"
WORKFLOW="$REPO_ROOT/.github/workflows/update-pics-data.yml"
HOURLY='0 * * * *'
WEEKLY='30 4 * * 0'
SEED_TAG='v2026.12.19-100000'
SEED_DEPOTS=1207
SEED_CHANGE_NUMBER=42000017
SEED_UPDATED='2026-12-19T10:00:00Z'

# Reads the steps of the one job into files: step.<n>.<key>, step.<n>.env.<NAME>, step.<n>.with.<name>,
# job.env.<NAME>, wf.env.<NAME>, wf.run-name, wf.concurrency.<key>, wf.permissions.<name> and steps.count.
# Block scalars keep their lines, dedented as YAML does.
read -r -d '' PARSE_AWK <<'AWK'
function indent_of(line,   i) { i = match(line, /[^ ]/); return i ? i - 1 : length(line) }
function scalar(v,   out, i, c) {
  sub(/^[ \t]+/, "", v)
  if (v ~ /^'/) {
    out = ""
    for (i = 2; i <= length(v); i++) {
      c = substr(v, i, 1)
      if (c == "'") { if (substr(v, i + 1, 1) == "'") { out = out "'"; i++; continue } return out }
      out = out c
    }
    return out
  }
  if (v ~ /^"/) {
    out = ""
    for (i = 2; i <= length(v); i++) {
      c = substr(v, i, 1)
      if (c == "\\") { i++; out = out substr(v, i, 1); continue }
      if (c == "\"") return out
      out = out c
    }
    return out
  }
  sub(/[ \t]+#.*$/, "", v)
  sub(/[ \t]+$/, "", v)
  return v
}
function emit(name, value,   path) { path = OUT "/" name; printf "%s", value > path; close(path) }
function finish_block(   v) {
  if (block_target == "") return
  v = block_text
  sub(/\n+$/, "", v)
  if (block_style ~ /^>/) gsub(/\n/, " ", v)
  if (block_style !~ /-$/) v = v "\n"
  emit(block_target, v)
  block_target = ""
}
function split_key(text,   i) {
  i = match(text, /:( |$)/)
  if (!i) { print "RUNNER-ERROR: workflow line " NR " is not a key: " text > "/dev/stderr"; failed = 1; exit 2 }
  k = substr(text, 1, i - 1)
  v = substr(text, i + 1)
  sub(/^[ \t]+/, "", v)
}
function set_value(name, raw, parent_indent) {
  if (raw ~ /^[|>][-+]?[ \t]*(#.*)?$/) {
    block_target = name; block_style = raw; sub(/[ \t].*$/, "", block_style)
    block_parent = parent_indent; block_indent = -1; block_text = ""
    return
  }
  emit(name, scalar(raw))
}
{
  line = $0
  sub(/\r$/, "", line)
  if (block_target != "") {
    if (line ~ /^[ \t]*$/) { if (block_indent >= 0) block_text = block_text "\n"; next }
    ind = indent_of(line)
    if (ind > block_parent) {
      if (block_indent < 0) block_indent = ind
      block_text = block_text substr(line, block_indent + 1) "\n"
      next
    }
    finish_block()
  }
  if (line ~ /^[ \t]*$/ || line ~ /^[ \t]*#/) next
  ind = indent_of(line)
  text = substr(line, ind + 1)
  if (ind == 0) {
    split_key(text)
    section = (k == "jobs") ? "jobs" : (k == "env") ? "wfenv" : (k == "concurrency" || k == "permissions") ? k : "other"
    if (k == "run-name") set_value("wf.run-name", v, ind)
    next
  }
  if (section == "other") next
  if (section == "concurrency" || section == "permissions") { if (ind == 2) { split_key(text); set_value("wf." section "." k, v, ind) } next }
  if (section == "wfenv") { if (ind == 2) { split_key(text); set_value("wf.env." k, v, ind) } next }
  if (ind == 2) {
    jobs++
    if (jobs > 1) { print "RUNNER-ERROR: the runner emulates one job only" > "/dev/stderr"; failed = 1; exit 2 }
    section = "job"
    next
  }
  if (ind == 4) {
    split_key(text)
    section = (k == "steps") ? "steps" : (k == "env") ? "jobenv" : "job"
    if (section == "job" && v != "") set_value("job.ignored", v, ind)
    next
  }
  if (section == "jobenv") { if (ind == 6) { split_key(text); set_value("job.env." k, v, ind) } next }
  if (section != "steps") next
  if (ind == 6 && text ~ /^- /) { steps++; sub_key = ""; text = substr(text, 3); ind = 8 }
  if (ind == 8) {
    split_key(text)
    if ((k == "env" || k == "with") && v == "") { sub_key = k; next }
    sub_key = ""
    set_value("step." steps "." k, v, ind)
    next
  }
  if (ind == 10 && sub_key != "") { split_key(text); set_value("step." steps "." sub_key "." k, v, ind); next }
  print "RUNNER-ERROR: workflow line " NR " has a shape the runner does not read: " line > "/dev/stderr"
  failed = 1
  exit 2
}
END {
  if (failed) exit 2
  finish_block()
  emit("steps.count", steps + 0)
}
AWK

# Evaluates GitHub expressions against the context file (key<TAB>typed value, one per line).
# MODE=template replaces every ${{ }} in the text; MODE=condition prints true or false for an if: value.
# Typed values: s<text>, n<number>, btrue, bfalse, z (null).
read -r -d '' EVAL_AWK <<'AWK'
function fail(msg) { print "RUNNER-ERROR: expression: " msg > "/dev/stderr"; failed = 1; exit 2 }
function unescape(s,   out, i, c, n) {
  out = ""
  for (i = 1; i <= length(s); i++) {
    c = substr(s, i, 1)
    if (c == "\\") { i++; n = substr(s, i, 1); out = out (n == "n" ? "\n" : n) } else out = out c
  }
  return out
}
function truthy(v,   t) {
  t = substr(v, 1, 1)
  if (t == "b") return v == "btrue"
  if (t == "s") return length(v) > 1
  if (t == "n") return (substr(v, 2) + 0) != 0
  return 0
}
function tostr(v,   t) { t = substr(v, 1, 1); if (t == "z") return ""; return substr(v, 2) }
function tonum(v,   t, s) {
  t = substr(v, 1, 1)
  if (t == "z") return 0
  if (t == "b") return v == "btrue"
  s = substr(v, 2)
  if (t == "n") return s + 0
  if (s ~ /^[ \t]*$/) return 0
  if (s ~ /^[ \t]*-?[0-9]+(\.[0-9]+)?[ \t]*$/) return s + 0
  not_a_number = 1
  return 0
}
function compare(a, b, op,   ta, tb, x, y, xbad) {
  ta = substr(a, 1, 1); tb = substr(b, 1, 1)
  if (ta == "s" && tb == "s") { x = tolower(substr(a, 2)); y = tolower(substr(b, 2)) }
  else if (ta == tb && ta != "n") { x = substr(a, 2); y = substr(b, 2) }
  else {
    not_a_number = 0; x = tonum(a); xbad = not_a_number
    not_a_number = 0; y = tonum(b)
    if (xbad || not_a_number) return op == "!="
  }
  if (op == "==") return x == y
  if (op == "!=") return x != y
  if (op == "<") return x < y
  if (op == ">") return x > y
  if (op == "<=") return x <= y
  return x >= y
}
function ws() { while (P <= L && index(" \t\n\r", substr(S, P, 1))) P++ }
function evaluate(e,   v) {
  S = e; P = 1; L = length(S)
  v = p_or()
  ws()
  if (P <= L) fail("unexpected text '" substr(S, P) "' in: " e)
  return v
}
function p_or(   v, r) {
  v = p_and()
  for (;;) { ws(); if (substr(S, P, 2) != "||") return v; P += 2; r = p_and(); if (!truthy(v)) v = r }
}
function p_and(   v, r) {
  v = p_cmp()
  for (;;) { ws(); if (substr(S, P, 2) != "&&") return v; P += 2; r = p_cmp(); if (truthy(v)) v = r }
}
function p_cmp(   a, b, op) {
  a = p_unary()
  ws()
  op = substr(S, P, 2)
  if (op == "==" || op == "!=" || op == "<=" || op == ">=") P += 2
  else { op = substr(S, P, 1); if (op == "<" || op == ">") P++; else return a }
  b = p_unary()
  return compare(a, b, op) ? "btrue" : "bfalse"
}
function p_unary() {
  ws()
  if (substr(S, P, 1) == "!" && substr(S, P + 1, 1) != "=") { P++; return truthy(p_unary()) ? "bfalse" : "btrue" }
  return p_primary()
}
function p_ident(   start) {
  start = P
  while (P <= L && substr(S, P, 1) ~ /[A-Za-z0-9_-]/) P++
  if (P == start) fail("expected a name at '" substr(S, P) "' in: " S)
  return substr(S, start, P - start)
}
function p_string(   out, c) {
  P++
  out = ""
  while (P <= L) {
    c = substr(S, P, 1)
    if (c == "'") { if (substr(S, P + 1, 1) == "'") { out = out "'"; P += 2; continue } P++; return out }
    out = out c
    P++
  }
  fail("unclosed string in: " S)
}
function p_primary(   c, start, name, args, n, v) {
  ws()
  c = substr(S, P, 1)
  if (c == "(") { P++; v = p_or(); ws(); if (substr(S, P, 1) != ")") fail("missing ) in: " S); P++; return v }
  if (c == "'") return "s" p_string()
  if (c ~ /[0-9]/ || (c == "-" && substr(S, P + 1, 1) ~ /[0-9]/)) {
    start = P; P++
    while (P <= L && substr(S, P, 1) ~ /[0-9.]/) P++
    return "n" substr(S, start, P - start)
  }
  if (c !~ /[A-Za-z_]/) fail("unexpected '" c "' in: " S)
  name = p_ident()
  ws()
  if (substr(S, P, 1) == "(") {
    P++; n = 0; ws()
    if (substr(S, P, 1) == ")") P++
    else for (;;) {
      args[++n] = p_or(); ws(); c = substr(S, P, 1); P++
      if (c == ")") break
      if (c != ",") fail("bad call in: " S)
    }
    return call(tolower(name), args, n)
  }
  if (name == "true") return "btrue"
  if (name == "false") return "bfalse"
  if (name == "null") return "z"
  for (;;) {
    c = substr(S, P, 1)
    if (c == ".") { P++; name = name "." p_ident(); continue }
    if (c == "[") { P++; v = p_or(); ws(); if (substr(S, P, 1) != "]") fail("missing ] in: " S); P++; name = name "." tostr(v); continue }
    break
  }
  return lookup(name)
}
function lookup(name,   key, top) {
  key = tolower(name)
  if (key in ctx) return ctx[key]
  top = key; sub(/\..*$/, "", top)
  if (top ~ /^(github|env|vars|job|steps|runner|secrets|inputs|matrix|needs|strategy)$/) return "z"
  fail("unknown context " name)
}
function call(name, args, n,   s, i, out) {
  if (name == "success") return ctx["job.status"] == "ssuccess" ? "btrue" : "bfalse"
  if (name == "failure") return ctx["job.status"] == "sfailure" ? "btrue" : "bfalse"
  if (name == "always") return "btrue"
  if (name == "cancelled") return "bfalse"
  if (name == "contains") return index(tolower(tostr(args[1])), tolower(tostr(args[2]))) ? "btrue" : "bfalse"
  if (name == "startswith") return index(tolower(tostr(args[1])), tolower(tostr(args[2]))) == 1 ? "btrue" : "bfalse"
  if (name == "endswith") {
    s = tolower(tostr(args[1])); out = tolower(tostr(args[2]))
    return (length(s) >= length(out) && substr(s, length(s) - length(out) + 1) == out) ? "btrue" : "bfalse"
  }
  if (name == "format") {
    s = tostr(args[1])
    for (i = 2; i <= n; i++) gsub("\\{" (i - 2) "\\}", tostr(args[i]), s)
    return "s" s
  }
  if (name == "fromjson") {
    s = tostr(args[1])
    if (s == "true" || s == "false") return "b" s
    if (s == "null") return "z"
    if (s ~ /^-?[0-9]+(\.[0-9]+)?$/) return "n" s
    if (s ~ /^".*"$/) return "s" substr(s, 2, length(s) - 2)
  }
  fail("the runner does not emulate " name "() in: " S)
}
BEGIN {
  while ((getline row < CTX) > 0) { t = index(row, "\t"); ctx[substr(row, 1, t - 1)] = unescape(substr(row, t + 1)) }
  close(CTX)
}
{ src = src (NR > 1 ? "\n" : "") $0 }
END {
  if (failed) exit 2
  if (MODE == "template") {
    out = ""; rest = src
    while ((i = index(rest, "${{")) > 0) {
      out = out substr(rest, 1, i - 1); rest = substr(rest, i + 3)
      j = index(rest, "}}")
      if (!j) fail("unclosed ${{ in: " src)
      out = out tostr(evaluate(substr(rest, 1, j - 1)))
      rest = substr(rest, j + 2)
    }
    printf "%s", out rest
  } else {
    e = src
    if (e ~ /^[ \t]*\$\{\{.*\}\}[ \t]*$/) { sub(/^[ \t]*\$\{\{/, "", e); sub(/\}\}[ \t]*$/, "", e) }
    if (e !~ /(success|failure|always|cancelled)[ \t]*\(/) e = "success() && (" e ")"
    print truthy(evaluate(e)) ? "true" : "false"
  }
}
AWK

# Writes to the script's own stderr (descriptor 3, opened by main), since a step's log may hold descriptor 2.
runner_error() {
  echo "RUNNER-ERROR: $*" >&3
  exit 2
}

ctx_set() {
  local key="${1,,}" value="$2"
  value="${value//\\/\\\\}"
  value="${value//$'\n'/\\n}"
  printf '%s\ts%s\n' "$key" "$value" >> "$CTX_FILE"
}

evaluate() {
  local mode="$1" text_file="$TEST_TMP/expression"
  printf '%s' "$2" > "$text_file"
  awk -v MODE="$mode" -v CTX="$CTX_FILE" "$EVAL_AWK" "$text_file"
}

read_value() {
  if [ -f "$1" ]; then cat "$1"; fi
}

# Calls "$3 <prefix> <name> <value>" for each name=value or name<<DELIMITER entry of a GITHUB_OUTPUT or GITHUB_ENV file.
read_entries() {
  local file="$1" prefix="$2" callback="$3" line name delimiter value
  [ -s "$file" ] || return 0
  while IFS= read -r line || [ -n "$line" ]; do
    if [[ $line =~ ^([A-Za-z0-9_.-]+)\<\<(.+)$ ]]; then
      name="${BASH_REMATCH[1]}"
      delimiter="${BASH_REMATCH[2]}"
      value=""
      local first=1
      while IFS= read -r line && [ "$line" != "$delimiter" ]; do
        if ((first)); then value="$line"; first=0; else value+=$'\n'"$line"; fi
      done
    elif [[ $line == *=* ]]; then
      name="${line%%=*}"
      value="${line#*=}"
    else
      continue
    fi
    "$callback" "$prefix" "$name" "$value"
  done < "$file"
}

add_output() { ctx_set "$1.$2" "$3"; }

add_env() {
  RUN_ENV+=("$2=$3")
  ctx_set "env.$2" "$3"
}

# Adds name=value for every file <prefix>.<NAME> in the parsed folder, values evaluated as templates.
add_env_files() {
  local prefix="$1" file name value
  for file in "$PARSED/$prefix".*; do
    [ -f "$file" ] || continue
    name="${file##*/$prefix.}"
    value="$(evaluate template "$(cat "$file")")" || exit 2
    STEP_ENV+=("$name=$value")
  done
}

resolve_path() {
  case "$1" in
    /*) echo "$1" ;;
    '~/'*) echo "$HOME_DIR/${1#\~/}" ;;
    *) echo "$WORKSPACE/$1" ;;
  esac
}

cache_restore() {
  local key="$1" restore_keys="$2" step_prefix="$3" folder matched="" prefix
  for folder in $(ls -d "$TEST_STATE"/caches/*/ 2>/dev/null | sort -r); do
    if [ "$(cat "$folder/key")" == "$key" ]; then matched="$folder"; break; fi
  done
  if [ -n "$matched" ]; then
    ctx_set "$step_prefix.outputs.cache-hit" true
  else
    ctx_set "$step_prefix.outputs.cache-hit" false
    while IFS= read -r prefix; do
      [ -n "$prefix" ] || continue
      for folder in $(ls -d "$TEST_STATE"/caches/*/ 2>/dev/null | sort -r); do
        if [[ "$(cat "$folder/key")" == "$prefix"* ]]; then matched="$folder"; break 2; fi
      done
    done <<< "$restore_keys"
  fi
  ctx_set "$step_prefix.outputs.cache-primary-key" "$key"
  if [ -n "$matched" ]; then
    ctx_set "$step_prefix.outputs.cache-matched-key" "$(cat "$matched/key")"
    tar -xPf "$matched/files.tar"
  fi
  [ -n "$matched" ] && [ "$(cat "$matched/key")" == "$key" ]
}

cache_save() {
  local key="$1" paths="$2" folder path
  local -a files=()
  for folder in "$TEST_STATE"/caches/*/; do
    if [ -f "$folder/key" ] && [ "$(cat "$folder/key")" == "$key" ]; then
      echo "Cache key $key already exists, not saved"
      return 0
    fi
  done
  while IFS= read -r path; do
    [ -n "$path" ] || continue
    path="$(resolve_path "$path")"
    if [ -e "$path" ]; then files+=("$path"); fi
  done <<< "$paths"
  if [ "${#files[@]}" -eq 0 ]; then
    echo "No file to cache for key $key"
    return 0
  fi
  CACHE_COUNT=$((CACHE_COUNT + 1))
  folder="$TEST_STATE/caches/$(printf '%04d' "$CACHE_COUNT")"
  mkdir -p "$folder"
  printf '%s' "$key" > "$folder/key"
  tar -cPf "$folder/files.tar" "${files[@]}"
}

with_value() {
  local file="$PARSED/step.$1.with.$2"
  [ -f "$file" ] || return 0
  evaluate template "$(cat "$file")"
}

# Runs one `uses:` step; prints nothing, sets the step's outputs, returns the step's exit code.
run_action() {
  local index="$1" action="$2" step_prefix="$3" key paths
  case "$action" in
    actions/checkout@* | actions/setup-dotnet@*) return 0 ;;
    actions/cache@* | actions/cache/restore@*)
      key="$(with_value "$index" key)" || exit 2
      paths="$(with_value "$index" path)" || exit 2
      if ! cache_restore "$key" "$(with_value "$index" restore-keys)" "$step_prefix" && [[ $action == actions/cache@* ]]; then
        POST_SAVES+=("$key"$'\t'"$paths")
      fi
      return 0 ;;
    actions/cache/save@*)
      key="$(with_value "$index" key)" || exit 2
      paths="$(with_value "$index" path)" || exit 2
      cache_save "$key" "$paths"
      return 0 ;;
    *) runner_error "the runner does not emulate the action $action" ;;
  esac
}

# Every absolute /tmp folder the workflow names. A hosted run starts on a fresh machine, so none of them may
# survive from an earlier emulated run or an earlier run of this script.
clear_machine_folders() {
  local folder
  for folder in $(grep -o '/tmp/[A-Za-z0-9_.-][A-Za-z0-9_.-]*' "$WORKFLOW" | sort -u); do
    case "$folder" in
      /tmp/. | /tmp/..) ;;
      *) rm -rf "$folder" ;;
    esac
  done
}

# Runs the workflow's job once, as one hosted run started by a schedule, or by a person when the first argument is
# "manual full" or "manual incremental". The run ID defaults to the digits of the label and the attempt to 1; a
# re-run passes the first attempt's run ID and a higher attempt.
# Leaves RUN_DIR/summary.md, RUN_DIR/steps (one "<outcome><TAB><name>" line per step) and RUN_DIR/job-status, and
# sets RUN_NAME and RUN_GROUP to the run's name and concurrency group, as GitHub works them out before any step.
run_workflow() {
  local schedule="$1" label="$2" run_id="${3:-${2//[!0-9]/}}" attempt="${4:-1}" event=schedule
  RUN_DIR="$TEST_TMP/$label"
  WORKSPACE="$RUN_DIR/workspace"
  PARSED="$RUN_DIR/parsed"
  CTX_FILE="$RUN_DIR/context"
  HOME_DIR="$RUN_DIR/home"
  mkdir -p "$WORKSPACE" "$PARSED" "$HOME_DIR" "$RUN_DIR/runner-temp"
  : > "$CTX_FILE"
  : > "$RUN_DIR/summary.md"
  : > "$RUN_DIR/steps"
  # A hosted run starts from a fresh checkout on a fresh machine: no output file and nothing under /tmp.
  (cd "$REPO_ROOT" && tar --exclude=./.git --exclude='./.[!g]*' --exclude='*/bin' --exclude='*/obj' \
    --exclude='*/TestResults' --exclude=./output -cf - .) | tar -xf - -C "$WORKSPACE"
  mkdir -p "$WORKSPACE/output"
  touch "$WORKSPACE/output/.gitkeep"
  clear_machine_folders

  awk -v OUT="$PARSED" "$PARSE_AWK" "$WORKFLOW" || exit 2

  if [[ $schedule == "manual "* ]]; then
    event=workflow_dispatch
    ctx_set github.event.inputs.mode "${schedule#manual }"
  else
    ctx_set github.event.schedule "$schedule"
  fi
  ctx_set github.event_name "$event"
  ctx_set github.repository example/lancache-pics
  ctx_set github.token fake-token
  ctx_set github.workspace "$WORKSPACE"
  ctx_set github.run_id "$run_id"
  ctx_set github.run_attempt "$attempt"
  ctx_set runner.temp "$RUN_DIR/runner-temp"
  ctx_set secrets.steam_key fake-key
  ctx_set job.status success
  local variable
  for variable in "$TEST_STATE"/variables/*; do
    [ -f "$variable" ] && ctx_set "vars.${variable##*/}" "$(cat "$variable")"
  done
  RUN_NAME="$(evaluate template "$(read_value "$PARSED/wf.run-name")")" || exit 2
  RUN_GROUP="$(evaluate template "$(read_value "$PARSED/wf.concurrency.group")")" || exit 2

  RUN_ENV=(
    "PATH=$TEST_TMP/bin:$PATH" "HOME=$HOME_DIR" "LANG=C.UTF-8" "CI=true" "GITHUB_ACTIONS=true"
    "GITHUB_WORKSPACE=$WORKSPACE" "RUNNER_TEMP=$RUN_DIR/runner-temp" "GITHUB_REPOSITORY=example/lancache-pics"
    "GITHUB_EVENT_NAME=$event" "GITHUB_STEP_SUMMARY=$RUN_DIR/summary.md"
    "TEST_STATE=$TEST_STATE" "TEST_SCENARIO=$TEST_SCENARIO" "TEST_RUN=$label"
  )
  STEP_ENV=()
  add_env_files wf.env
  add_env_files job.env
  RUN_ENV+=("${STEP_ENV[@]}")
  POST_SAVES=()

  local count index name id condition outcome conclusion script exit_code directory action step_prefix
  count="$(cat "$PARSED/steps.count")"
  for ((index = 1; index <= count; index++)); do
    local step="$PARSED/step.$index"
    name="$(read_value "$step.name")"
    id="$(read_value "$step.id")"
    step_prefix="steps.${id:-step$index}"
    condition="$(read_value "$step.if")"
    [ -n "$condition" ] || condition='success()'
    condition="$(evaluate condition "$condition")" || exit 2
    if [ "$condition" != true ]; then
      ctx_set "$step_prefix.outcome" skipped
      ctx_set "$step_prefix.conclusion" skipped
      printf 'skipped\t%s\n' "$name" >> "$RUN_DIR/steps"
      continue
    fi
    : > "$RUN_DIR/output.$index"
    : > "$RUN_DIR/env.$index"
    action="$(read_value "$step.uses")"
    if [ -n "$action" ]; then
      run_action "$index" "$action" "$step_prefix" > "$RUN_DIR/log.$index" 2>&1
      exit_code=$?
    else
      local step_shell
      local -a bash_flags=(-e)
      step_shell="$(read_value "$step.shell")"
      [ -z "$step_shell" ] || [ "$step_shell" == bash ] \
        || runner_error "step '$name' uses a shell the runner does not emulate"
      [ "$step_shell" != bash ] || bash_flags=(-eo pipefail)
      script="$(evaluate template "$(read_value "$step.run")")" || exit 2
      printf '%s\n' "$script" > "$RUN_DIR/script.$index.sh"
      STEP_ENV=()
      add_env_files "step.$index.env"
      directory="$WORKSPACE"
      [ -z "$(read_value "$step.working-directory")" ] || directory="$WORKSPACE/$(read_value "$step.working-directory")"
      (cd "$directory" && env -i "${RUN_ENV[@]}" "${STEP_ENV[@]}" \
        "GITHUB_OUTPUT=$RUN_DIR/output.$index" "GITHUB_ENV=$RUN_DIR/env.$index" \
        bash --noprofile --norc "${bash_flags[@]}" "$RUN_DIR/script.$index.sh") > "$RUN_DIR/log.$index" 2>&1
      exit_code=$?
    fi
    if [ -s "$TEST_STATE/unsupported" ]; then
      runner_error "step '$name' called a fake command in a way it does not emulate: $(cat "$TEST_STATE/unsupported")"
    fi
    outcome=success
    [ "$exit_code" -eq 0 ] || outcome=failure
    conclusion="$outcome"
    if [ "$outcome" == failure ] && [ "$(evaluate template "$(read_value "$step.continue-on-error")")" == true ]; then
      conclusion=success
    fi
    [ "$conclusion" == success ] || ctx_set job.status failure
    ctx_set "$step_prefix.outcome" "$outcome"
    ctx_set "$step_prefix.conclusion" "$conclusion"
    read_entries "$RUN_DIR/output.$index" "$step_prefix.outputs" add_output
    read_entries "$RUN_DIR/env.$index" env add_env
    printf '%s\t%s\n' "$outcome" "$name" >> "$RUN_DIR/steps"
  done

  local status saved
  status="$(evaluate template '${{ job.status }}')" || exit 2
  if [ "$status" == success ]; then
    for saved in "${POST_SAVES[@]}"; do
      cache_save "${saved%%$'\t'*}" "${saved#*$'\t'}" >> "$RUN_DIR/post.log" 2>&1
    done
  fi
  echo "$status" > "$RUN_DIR/job-status"
}

# ---- fake commands (run by the step scripts through the files in $TEST_TMP/bin) ----

unsupported() {
  echo "$*" >> "$TEST_STATE/unsupported"
  echo "fake command: unsupported: $*" >&2
  exit 1
}

release_folders() {
  ls -d "$TEST_STATE"/releases/*/ 2>/dev/null | sort -r | sed 's#/$##'
}

release_folder() {
  local folder draft_match=""
  for folder in $(release_folders); do
    if [ "$(cat "$folder/tag")" == "$1" ]; then
      if ! is_draft "$folder"; then
        echo "$folder"
        return 0
      fi
      [ -n "$draft_match" ] || draft_match="$folder"
    fi
  done
  if [ -n "$draft_match" ]; then
    echo "$draft_match"
    return 0
  fi
  return 1
}

release_folder_by_id() {
  local folder
  for folder in $(release_folders); do
    if [ "$(cat "$folder/id")" == "$1" ]; then echo "$folder"; return 0; fi
  done
  return 1
}

is_draft() {
  [ "$(cat "$1/draft")" == true ]
}

# releases/latest and gh's "latest release" (no tag given) both skip drafts.
latest_release_folder() {
  local folder
  for folder in $(release_folders); do
    if ! is_draft "$folder"; then echo "$folder"; return 0; fi
  done
}

release_list_json() {
  local exclude_drafts="$1" folder latest
  latest="$(latest_release_folder)"
  for folder in $(release_folders); do
    if [ "$exclude_drafts" == true ] && is_draft "$folder"; then continue; fi
    jq -n --arg tag "$(cat "$folder/tag")" --arg title "$(cat "$folder/title")" --arg created "$(cat "$folder/created")" \
      --argjson draft "$(cat "$folder/draft")" --argjson latest "$([ "$folder" == "$latest" ] && echo true || echo false)" \
      '{tagName: $tag, name: $title, isDraft: $draft, isPrerelease: false, isLatest: $latest, createdAt: $created,
        publishedAt: (if $draft then null else $created end)}'
  done | jq -s '.'
}

release_view_json() {
  local folder="$1" asset
  for asset in "$folder"/assets/*; do
    [ -f "$asset" ] || continue
    jq -n --arg name "${asset##*/}" --argjson size "$(wc -c < "$asset")" '{name: $name, size: $size}'
  done | jq -s --arg tag "$(cat "$folder/tag")" --arg title "$(cat "$folder/title")" --arg body "$(cat "$folder/notes")" \
    --arg created "$(cat "$folder/created")" --argjson draft "$(cat "$folder/draft")" \
    '{tagName: $tag, name: $title, body: $body, createdAt: $created, publishedAt: (if $draft then null else $created end),
      isDraft: $draft, isPrerelease: false, assets: .}'
}

release_api_list_json() {
  local folder
  for folder in $(release_folders); do
    jq -n --argjson id "$(cat "$folder/id")" --arg tag "$(cat "$folder/tag")" \
      --argjson draft "$(cat "$folder/draft")" --arg author "$(cat "$folder/author")" \
      '{id: $id, tag_name: (if $tag == "" then null else $tag end), draft: $draft, author: {login: $author}}'
  done | jq -s '.'
}

print_json() {
  if [ -n "$2" ]; then
    jq -r "($2) | if . == null then empty else . end" <<< "$1"
  else
    echo "$1"
  fi
}

new_release() {
  local tag="$1" title="$2" notes="$3" draft="$4" author="${5:-github-actions[bot]}" count id=1
  count=$(($(ls -d "$TEST_STATE"/releases/*/ 2>/dev/null | wc -l) + 1))
  if [ -f "$TEST_STATE/next-release-id" ]; then
    id=$(($(cat "$TEST_STATE/next-release-id") + 1))
  fi
  printf '%s' "$id" > "$TEST_STATE/next-release-id"
  local folder
  folder="$TEST_STATE/releases/$(printf '%04d' "$count")-$(date -u +%s%N)"
  mkdir -p "$folder/assets"
  printf '%s' "$id" > "$folder/id"
  printf '%s' "$tag" > "$folder/tag"
  printf '%s' "${title:-$tag}" > "$folder/title"
  printf '%s' "$notes" > "$folder/notes"
  printf '%s' "$draft" > "$folder/draft"
  printf '%s' "$author" > "$folder/author"
  date -u +%FT%TZ > "$folder/created"
  echo "$folder"
}

# A transient GitHub API failure the test arms in $TEST_STATE/fault as "<gh release command> <point>". The two
# questions before a publish have names of their own: run-list, and newest for the release list. Points:
# before (the call changes nothing), after (the change is made, the answer is lost), and for create also
# after-release (the release exists without its asset). always fails every call before its change, after-always
# fails every call after its change, hang never answers once (for create, upload and edit), and hang-always never
# answers on every call; each of those four stays counted in $TEST_STATE/fault-failures and all but hang stay armed.
take_fault() {
  local armed point
  [ -f "$TEST_STATE/fault" ] || return 0
  armed="$(cat "$TEST_STATE/fault")"
  if [ "${armed%% *}" == "$1" ]; then
    point="${armed#* }"
    case "$point" in
      always)
        echo "$1" >> "$TEST_STATE/fault-failures"
        echo before
        return 0 ;;
      after-always)
        echo "$1" >> "$TEST_STATE/fault-failures"
        echo after
        return 0 ;;
      hang-always)
        echo "$1" >> "$TEST_STATE/fault-failures"
        echo hang
        return 0 ;;
      hang)
        echo "$1" >> "$TEST_STATE/fault-failures"
        rm -f "$TEST_STATE/fault"
        echo hang
        return 0 ;;
    esac
    rm -f "$TEST_STATE/fault"
    echo "$point"
  fi
}

# Simulates a GitHub call that never answers. It sleeps longer than fake_timeout allows so timeout kills it
# when present; when nothing stops it, it records the call in $TEST_STATE/hang-finished and exits 1 so the run ends.
hang_call() {
  local verb="$1"
  printf '%s\t%s\n' "$verb" "${FAKE_TIMEOUT_LIMIT:-none}" >> "$TEST_STATE/hang-log"
  sleep 10
  printf '%s\t%s\n' "$verb" "${FAKE_TIMEOUT_LIMIT:-none}" >> "$TEST_STATE/hang-finished"
  exit 1
}

transient_failure() {
  echo "HTTP 502: Bad Gateway (https://api.github.com/repos/example/lancache-pics/releases)" >&2
  exit 1
}

# Runs when each fake gh call ends: records every published release that has no map at that moment,
# since releases/latest/download would then answer 404 to the manager.
record_published_without_asset() {
  local folder
  for folder in $(release_folders); do
    if ! is_draft "$folder" && [ ! -f "$folder/assets/pics_depot_mappings.json" ]; then
      printf '%s after gh %s\n' "$(cat "$folder/tag")" "$GH_CALL" >> "$TEST_STATE/published-without-asset"
    fi
  done
}

fake_gh() {
  local group="${1:-}" command=""
  if [ "$group" == api ]; then
    shift || true
  else
    command="${2:-}"
    shift 2 || true
  fi
  local -a positional=() patterns=()
  local limit=30 json="" query="" directory="." output="" title="" notes="" notes_file="" body="" clobber=false
  local exclude_drafts=false draft="" paginate=false method=GET workflow="" status=""
  while [ $# -gt 0 ]; do
    case "$1" in
      --draft) draft=true; shift ;;
      --draft=true | --draft=false) draft="${1#*=}"; shift ;;
      --latest | --latest=true) shift ;;
      --exclude-drafts) exclude_drafts=true; shift ;;
      --paginate) paginate=true; shift ;;
      --*=*) set -- "${1%%=*}" "${1#*=}" "${@:2}"; continue ;;
      --limit | -L) limit="$2"; shift 2 ;;
      --json) json="$2"; shift 2 ;;
      -q | --jq) query="$2"; shift 2 ;;
      -p | --pattern) patterns+=("$2"); shift 2 ;;
      -D | --dir) directory="$2"; shift 2 ;;
      -O | --output) output="$2"; shift 2 ;;
      -t | --title) title="$2"; shift 2 ;;
      -n | --notes) notes="$2"; shift 2 ;;
      -F | --notes-file) notes_file="$2"; shift 2 ;;
      -b | --body) body="$2"; shift 2 ;;
      -X | --method) method="$2"; shift 2 ;;
      -R | --repo) shift 2 ;;
      -w | --workflow) workflow="$2"; shift 2 ;;
      -s | --status) status="$2"; shift 2 ;;
      --clobber) clobber=true; shift ;;
      --exclude-pre-releases | --yes | -y | --cleanup-tag | --verify-tag) shift ;;
      -*) unsupported "gh $group $command $1" ;;
      *) positional+=("$1"); shift ;;
    esac
  done
  [ -z "$notes_file" ] || notes="$(cat "$notes_file")"
  local folder asset file name fault
  case "$group $command" in
    "api ")
      [ ${#positional[@]} -eq 1 ] || unsupported "gh api ${positional[*]}"
      local endpoint="${positional[0]}" path query_part="" per_page=30 release_id tag
      path="${endpoint%%\?*}"
      [ "$path" == "$endpoint" ] || query_part="${endpoint#*\?}"
      if [[ $query_part =~ per_page=([0-9]+) ]]; then
        per_page="${BASH_REMATCH[1]}"
      fi
      case "$method $path" in
        "GET repos/example/lancache-pics/releases")
          local items total offset=0
          items="$(release_api_list_json)"
          if $paginate; then
            total="$(jq 'length' <<< "$items")"
            while [ "$offset" -lt "$total" ]; do
              jq --argjson offset "$offset" --argjson size "$per_page" '.[$offset:($offset + $size)]' <<< "$items"
              offset=$((offset + per_page))
            done
            [ "$total" -gt 0 ] || echo "[]"
          else
            jq --argjson size "$per_page" '.[0:$size]' <<< "$items"
          fi ;;
        "DELETE repos/example/lancache-pics/releases/"*)
          release_id="${path##*/}"
          folder="$(release_folder_by_id "$release_id")" || { echo "HTTP 404: Not Found" >&2; exit 1; }
          tag="$(cat "$folder/tag")"
          rm -rf "$folder"
          printf 'delete\t%s\t%s\t%s\n' "$TEST_RUN" "$tag" "$release_id" >> "$TEST_STATE/gh.log" ;;
        *) unsupported "gh api $method $endpoint" ;;
      esac ;;
    # Answers with the names in $TEST_STATE/runs-in-progress, one per line.
    "run list")
      [ "$workflow $status $json" == "update-pics-data.yml in_progress displayTitle" ] || unsupported "gh run list --workflow $workflow --status $status --json $json"
      printf '%s runs\n' "$TEST_RUN" >> "$TEST_STATE/questions"
      fault="$(take_fault run-list)"
      [ "$fault" != before ] || transient_failure
      print_json "$(cat "$TEST_STATE/runs-in-progress" 2> /dev/null | jq -R -s 'split("\n") | map(select(. != "") | {displayTitle: .})')" "$query" ;;
    "release list")
      # A lookup of the newest release by a run that already made its draft is the second question of the publish step.
      if [ "$exclude_drafts $limit" == "true 1" ] && grep -q "^create"$'\t'"$TEST_RUN"$'\t' "$TEST_STATE/gh.log"; then
        printf '%s newest\n' "$TEST_RUN" >> "$TEST_STATE/questions"
        fault="$(take_fault newest)"
        [ "$fault" != before ] || transient_failure
      fi
      fault="$(take_fault list)"
      [ "$fault" != before ] || transient_failure
      if [ -n "$json" ]; then
        print_json "$(release_list_json "$exclude_drafts" | jq --argjson limit "$limit" '.[0:$limit]')" "$query"
      else
        release_list_json "$exclude_drafts" | jq -r --argjson limit "$limit" \
          '.[0:$limit][] | [.name, (if .isDraft then "Draft" elif .isLatest then "Latest" else "" end), .tagName, .createdAt] | @tsv'
      fi ;;
    "release view")
      folder="$(if [ ${#positional[@]} -gt 0 ]; then release_folder "${positional[0]}"; else latest_release_folder; fi)"
      [ -n "$folder" ] || { echo "release not found" >&2; exit 1; }
      if [ -n "$json" ]; then print_json "$(release_view_json "$folder")" "$query"; else release_view_json "$folder"; fi ;;
    "release download")
      folder="$(if [ ${#positional[@]} -gt 0 ]; then release_folder "${positional[0]}"; else latest_release_folder; fi)"
      [ -n "$folder" ] || { echo "release not found" >&2; exit 1; }
      local found=false
      mkdir -p "$directory"
      for asset in "$folder"/assets/*; do
        [ -f "$asset" ] || continue
        name="${asset##*/}"
        if [ ${#patterns[@]} -gt 0 ]; then
          local matched=false pattern
          for pattern in "${patterns[@]}"; do
            [[ $name == $pattern ]] && matched=true
          done
          $matched || continue
        fi
        file="${output:-$directory/$name}"
        if [ -e "$file" ] && ! $clobber; then echo "$file already exists" >&2; exit 1; fi
        cp "$asset" "$file"
        found=true
      done
      $found || { echo "no assets match the file pattern" >&2; exit 1; } ;;
    "release create")
      [ ${#positional[@]} -gt 0 ] || unsupported "gh release create without a tag"
      if release_folder "${positional[0]}" > /dev/null; then
        echo "a release with the same tag name already exists: ${positional[0]}" >&2
        exit 1
      fi
      [ "$draft" != false ] || unsupported "gh release create --draft=false"
      fault="$(take_fault create)"
      [ "$fault" != before ] || transient_failure
      # gh 2.x creates a release that has files as a draft, uploads the files, then publishes it, so a
      # failure between those calls leaves a draft without its file, never a published one.
      folder="$(new_release "${positional[0]}" "$title" "$notes" true)"
      printf 'create\t%s\t%s\n' "$TEST_RUN" "${positional[0]}" >> "$TEST_STATE/gh.log"
      [ "$fault" != after-release ] || transient_failure
      [ "$fault" != hang ] || hang_call create
      for file in "${positional[@]:1}"; do cp "${file%%#*}" "$folder/assets/"; done
      [ "$draft" == true ] || printf false > "$folder/draft"
      [ "$fault" != after ] || transient_failure
      echo "https://github.com/example/lancache-pics/releases/tag/${positional[0]}" ;;
    "release upload")
      folder="$(release_folder "${positional[0]}")" || { echo "release not found" >&2; exit 1; }
      fault="$(take_fault upload)"
      [ "$fault" != before ] || transient_failure
      [ "$fault" != hang ] || hang_call upload
      for file in "${positional[@]:1}"; do
        name="${file%%#*}"
        name="${name##*/}"
        if [ -e "$folder/assets/$name" ] && ! $clobber; then echo "asset $name already exists" >&2; exit 1; fi
        cp "${file%%#*}" "$folder/assets/$name"
      done
      printf 'upload\t%s\t%s\n' "$TEST_RUN" "${positional[0]}" >> "$TEST_STATE/gh.log"
      [ "$fault" != after ] || transient_failure ;;
    "release delete")
      folder="$(release_folder "${positional[0]}")" || { echo "release not found" >&2; exit 1; }
      rm -rf "$folder"
      printf 'delete\t%s\t%s\n' "$TEST_RUN" "${positional[0]}" >> "$TEST_STATE/gh.log" ;;
    "release delete-asset")
      folder="$(release_folder "${positional[0]}")" || { echo "release not found" >&2; exit 1; }
      rm -f "$folder/assets/${positional[1]}" ;;
    "release edit")
      folder="$(release_folder "${positional[0]}")" || { echo "release not found" >&2; exit 1; }
      fault="$(take_fault edit)"
      [ "$fault" != before ] || transient_failure
      [ -z "$title" ] || printf '%s' "$title" > "$folder/title"
      [ -z "$notes" ] || printf '%s' "$notes" > "$folder/notes"
      [ -z "$draft" ] || printf '%s' "$draft" > "$folder/draft"
      printf 'edit\t%s\t%s\n' "$TEST_RUN" "${positional[0]}" >> "$TEST_STATE/gh.log"
      [ "$fault" != hang ] || { record_published_without_asset; hang_call edit; }
      [ "$fault" != after ] || transient_failure ;;
    "variable get")
      [ -f "$TEST_STATE/variables/${positional[0]}" ] || { echo "variable ${positional[0]} was not found" >&2; exit 1; }
      cat "$TEST_STATE/variables/${positional[0]}"; echo ;;
    "variable set")
      mkdir -p "$TEST_STATE/variables"
      if [ -n "$body" ]; then printf '%s' "$body" > "$TEST_STATE/variables/${positional[0]}"; else cat > "$TEST_STATE/variables/${positional[0]}"; fi ;;
    "variable list")
      for file in "$TEST_STATE"/variables/*; do [ -f "$file" ] && printf '%s\t%s\n' "${file##*/}" "$(cat "$file")"; done ;;
    *) unsupported "gh $group $command" ;;
  esac
}

# Stands in for the collector. It records what it started from, then acts out the test's scenario:
# collector-fails exits 1 and writes nothing; no-depot-change and depot-change write a map that reached
# the change number in $TEST_STATE/steam-change-number, the second one with one depot more; first-map writes a map of
# 200,000 depots without a seed. While it works, another run publishes the release named in
# $TEST_STATE/release-during-run, when the test wrote that file.
fake_collector() {
  local map=output/pics_depot_mappings.json change_number now folder
  echo "$TEST_RUN" >> "$TEST_STATE/collector-runs"
  printf '%s\n' "$@" > "$TEST_STATE/collector-arguments.$TEST_RUN"
  env > "$TEST_STATE/collector-environment.$TEST_RUN"
  if [ -f "$map" ]; then
    jq -r '.metadata.lastChangeNumber' "$map" > "$TEST_STATE/collector-seed.$TEST_RUN"
  else
    echo none > "$TEST_STATE/collector-seed.$TEST_RUN"
  fi
  if [ -f "$TEST_STATE/release-during-run" ]; then
    folder="$(new_release "$(cat "$TEST_STATE/release-during-run")" "Steam Data Update" "notes" false)"
    make_map "$SEED_DEPOTS" 42000400 "$SEED_UPDATED" > "$folder/assets/pics_depot_mappings.json"
  fi
  case "$TEST_SCENARIO" in
    collector-fails)
      echo "::error::Steam did not answer"
      return 1 ;;
    no-depot-change | depot-change)
      [ -f "$map" ] || { echo "::error::no seed map"; return 1; }
      change_number="$(cat "$TEST_STATE/steam-change-number")"
      now="$(date -u +%FT%TZ)"
      jq --argjson number "$change_number" --arg now "$now" --arg scenario "$TEST_SCENARIO" '
        .metadata.lastChangeNumber = $number | .metadata.lastUpdated = $now | .metadata.nextUpdateDue = $now
        | if $scenario == "depot-change" then .depotMappings["99999"] = (.depotMappings | to_entries[0].value) else . end
        | .metadata.totalMappings = (.depotMappings | length)' "$map" > "$map.next"
      mv "$map.next" "$map" ;;
    first-map) make_map 200000 "$(cat "$TEST_STATE/steam-change-number")" "$(date -u +%FT%TZ)" > "$map" ;;
    *) unsupported "collector scenario $TEST_SCENARIO" ;;
  esac
}

fake_dotnet() {
  case "${1:-}" in
    restore | build) return 0 ;;
    run)
      local -a arguments=()
      local after_separator=false argument
      for argument in "${@:2}"; do
        if $after_separator; then arguments+=("$argument"); elif [ "$argument" == -- ]; then after_separator=true; fi
      done
      fake_collector "${arguments[@]}" ;;
    *) unsupported "dotnet $*" ;;
  esac
}

fake_timeout() {
  local duration="${1:-}" short_limit
  shift || true
  case "$duration" in
    180 | 180s | 30 | 30s) short_limit=4 ;;
    *) short_limit="$duration" ;;
  esac
  FAKE_TIMEOUT_LIMIT="$duration" command -p timeout "$short_limit" "$@"
}

# ---- fixtures ----

make_map() {
  jq -n --argjson count "$1" --argjson number "$2" --arg updated "$3" '{
    metadata: {lastUpdated: $updated, totalMappings: $count, version: "2.0", nextUpdateDue: $updated,
      lastChangeNumber: $number, pendingAppIds: []},
    depotMappings: ([range(0; $count)] | map({key: (1000 + . | tostring), value: {ownerId: (900 + .), appIds: [900 + .],
      appNames: ["Game \(900 + .)"], appTypes: ["game"], appHeaderImages: [""], relationships: [],
      discoveredAt: "2026-12-01T00:00:00Z"}}) | from_entries)}'
}

# A fresh test folder whose only release is the seed: SEED_DEPOTS depots at change number SEED_CHANGE_NUMBER.
start_test() {
  TEST_TMP="$(mktemp -d)"
  TEST_STATE="$TEST_TMP/state"
  CACHE_COUNT=0
  mkdir -p "$TEST_STATE/releases" "$TEST_STATE/caches" "$TEST_STATE/variables" "$TEST_TMP/bin"
  : > "$TEST_STATE/gh.log"
  local tool
  for tool in gh dotnet timeout; do
    printf '#!/usr/bin/env bash\nexec bash %q __fake %s "$@"\n' "$TEST_FILE" "$tool" > "$TEST_TMP/bin/$tool"
    chmod +x "$TEST_TMP/bin/$tool"
  done
  local folder
  folder="$(new_release "$SEED_TAG" "Steam Data Update - 2026-12-19" "seed" false)"
  printf '%s' "$SEED_UPDATED" > "$folder/created"
  make_map "$SEED_DEPOTS" "$SEED_CHANGE_NUMBER" "$SEED_UPDATED" > "$folder/assets/pics_depot_mappings.json"
}

# Also runs when the script exits, so a test that stops at runner_error or an unexpected exit leaves no folder.
end_test() {
  if [ -n "${TEST_TMP:-}" ]; then
    rm -rf "$TEST_TMP"
  fi
  TEST_TMP=""
  clear_machine_folders
}

steps_of() {
  sed 's/^/    /' "$RUN_DIR/steps"
}

step_outcome() {
  awk -F'\t' -v name="$1" '$2 == name { print $1 }' "$RUN_DIR/steps"
}

check_single_published_release() {
  local label="$1" releases newest failures=0
  if [ "$(cat "$RUN_DIR/job-status")" != success ]; then
    echo "  fault $label: the run failed:"
    steps_of
    failures=$((failures + 1))
  fi
  releases="$(release_folders | wc -l)"
  if [ "$releases" -ne 2 ]; then
    echo "  fault $label: the run left $((releases - 1)) new releases (drafts included) instead of 1"
    failures=$((failures + 1))
  fi
  newest="$(latest_release_folder)"
  if [ "$(cat "$newest/tag")" == "$SEED_TAG" ] || ! cmp -s "$newest/assets/pics_depot_mappings.json" "$RUN_DIR/workspace/output/pics_depot_mappings.json"; then
    echo "  fault $label: the latest published release $(cat "$newest/tag") does not hold this run's map"
    failures=$((failures + 1))
  fi
  if [ -s "$TEST_STATE/published-without-asset" ]; then
    echo "  fault $label: a published release was without its map: $(head -n 1 "$TEST_STATE/published-without-asset")"
    failures=$((failures + 1))
  fi
  [ "$failures" -eq 0 ]
}

check_no_draft_left() {
  local label="$1" folder drafts=""
  for folder in $(release_folders); do
    if is_draft "$folder"; then
      drafts+=" $(cat "$folder/tag") ($([ -f "$folder/assets/pics_depot_mappings.json" ] && echo with || echo without) its map)"
    fi
  done
  if [ -n "$drafts" ]; then
    echo "  fault $label: the run left a draft release behind:$drafts"
    return 1
  fi
}

# ---- tests ----

# The run summary after a run whose collector failed and wrote nothing must not show the seed release's
# figures as this run's result.
failed_collector_run_summary_shows_no_seed_figures() {
  local schedule mode value failures=0
  for mode in incremental full; do
    schedule="$HOURLY"
    [ "$mode" == incremental ] || schedule="$WEEKLY"
    start_test
    TEST_SCENARIO=collector-fails
    run_workflow "$schedule" "run1-$mode"
    grep -qx "run1-$mode" "$TEST_STATE/collector-runs" 2> /dev/null \
      || runner_error "the $mode run never started the collector:"$'\n'"$(steps_of)"
    if [ ! -s "$RUN_DIR/summary.md" ]; then
      echo "  $mode run: the collector failed and the run summary is empty"
      failures=$((failures + 1))
    fi
    for value in "$SEED_DEPOTS" "$SEED_CHANGE_NUMBER" "$SEED_UPDATED"; do
      if grep -Fqw -- "$value" "$RUN_DIR/summary.md"; then
        echo "  $mode run: the collector failed and wrote nothing, yet the run summary shows the seed release's value $value as this run's result:"
        sed 's/^/    | /' "$RUN_DIR/summary.md"
        failures=$((failures + 1))
        break
      fi
    done
    end_test
  done
  [ "$failures" -eq 0 ]
}

# An hourly run that reaches a new change number without any depot mapping change must hand that change
# number to the next run, without publishing a new release only because the number moved.
change_number_without_depot_change_reaches_the_next_run() {
  local reached=42000500 created started arguments environment
  start_test
  TEST_SCENARIO=no-depot-change
  echo "$reached" > "$TEST_STATE/steam-change-number"
  run_workflow "$HOURLY" run1
  if [ "$(cat "$RUN_DIR/job-status")" != success ]; then
    runner_error "run 1 did not succeed, so it cannot show what the next run starts from:"$'\n'"$(steps_of)"
  fi
  created="$(grep -c "^create"$'\t'"run1"$'\t' "$TEST_STATE/gh.log")"
  echo 42000900 > "$TEST_STATE/steam-change-number"
  run_workflow "$HOURLY" run2
  grep -qx run2 "$TEST_STATE/collector-runs" || runner_error "run 2 never started the collector:"$'\n'"$(steps_of)"
  started="$(cat "$TEST_STATE/collector-seed.run2")"
  arguments="$(tr '\n' ' ' < "$TEST_STATE/collector-arguments.run2")"
  environment="$(grep -c "=$reached\$" "$TEST_STATE/collector-environment.run2")"
  end_test
  local failures=0
  if [ "$created" -ne 0 ]; then
    echo "  run 1 published $created new release(s) although no depot mapping changed"
    failures=$((failures + 1))
  fi
  if [ "$started" != "$reached" ] && [[ " $arguments" != *" $reached "* ]] && [ "$environment" -eq 0 ]; then
    echo "  run 2 started from change number $started (arguments: $arguments), not $reached, the change number run 1 reached; the hour's changes-since window was lost"
    failures=$((failures + 1))
  fi
  [ "$failures" -eq 0 ]
}

# One transient GitHub API failure while publishing must not fail the run. The run must leave exactly one
# new release, published, holding the new map and served as the latest, and no published release may ever
# be without its map. Tried for each publishing call: gh release create failing before anything exists,
# after the release exists without its file, and after everything exists but the answer was lost; gh
# release upload and gh release edit failing before and after their change. A fault on a call the
# workflow never makes leaves that case a plain run.
publish_survives_one_transient_failure() {
  local fault label failures=0
  for fault in "create before" "create after-release" "create after" "upload before" "upload after" "edit before" "edit after"; do
    label="${fault// /-}"
    start_test
    TEST_SCENARIO=depot-change
    echo 42000500 > "$TEST_STATE/steam-change-number"
    echo "$fault" > "$TEST_STATE/fault"
    run_workflow "$HOURLY" "run1-$label"
    if [ -f "$TEST_STATE/fault" ] && [ "${fault%% *}" == create ]; then
      runner_error "the $label run never called gh release create:"$'\n'"$(steps_of)"
    fi
    if ! check_single_published_release "$label"; then
      failures=$((failures + 1))
    fi
    end_test
  done
  [ "$failures" -eq 0 ]
}

# A re-run attempt of an hourly run that published nothing reaches a newer change number than the first
# attempt; the next run must start from the re-run's number, so the re-run's hand-off may not be dropped
# for colliding with the first attempt's.
rerun_attempt_change_number_reaches_the_next_run() {
  local first=42000500 rerun=42000700 started arguments environment
  start_test
  TEST_SCENARIO=no-depot-change
  echo "$first" > "$TEST_STATE/steam-change-number"
  run_workflow "$HOURLY" run1 1 1
  [ "$(cat "$RUN_DIR/job-status")" == success ] || runner_error "run 1 did not succeed:"$'\n'"$(steps_of)"
  echo "$rerun" > "$TEST_STATE/steam-change-number"
  run_workflow "$HOURLY" run1-attempt2 1 2
  [ "$(cat "$RUN_DIR/job-status")" == success ] || runner_error "the re-run of run 1 did not succeed:"$'\n'"$(steps_of)"
  echo 42000900 > "$TEST_STATE/steam-change-number"
  run_workflow "$HOURLY" run2 2 1
  grep -qx run2 "$TEST_STATE/collector-runs" || runner_error "run 2 never started the collector:"$'\n'"$(steps_of)"
  started="$(cat "$TEST_STATE/collector-seed.run2")"
  arguments="$(tr '\n' ' ' < "$TEST_STATE/collector-arguments.run2")"
  environment="$(grep -c "=$rerun\$" "$TEST_STATE/collector-environment.run2")"
  end_test
  if [ "$started" != "$rerun" ] && [[ " $arguments" != *" $rerun "* ]] && [ "$environment" -eq 0 ]; then
    echo "  run 2 started from change number $started (arguments: $arguments), not $rerun, the change number attempt 2 of run 1 reached; the re-run's hand-off was dropped"
    return 1
  fi
}

# A publish whose every upload try fails, or whose every try to publish the draft fails, must not leave a
# draft release behind: no later run or cleanup step ever deletes one.
failed_publish_leaves_no_draft() {
  local fault label failures=0
  for fault in "upload always" "edit always"; do
    label="${fault// /-}"
    start_test
    TEST_SCENARIO=depot-change
    echo 42000500 > "$TEST_STATE/steam-change-number"
    echo "$fault" > "$TEST_STATE/fault"
    run_workflow "$HOURLY" "run1-$label"
    [ -s "$TEST_STATE/fault-failures" ] || runner_error "the $label run never called gh release ${fault%% *}:"$'\n'"$(steps_of)"
    if ! check_no_draft_left "$label"; then
      failures=$((failures + 1))
    fi
    end_test
  done
  [ "$failures" -eq 0 ]
}

# A first run with no release must finish the download step cleanly and start the collector unseeded.
first_run_without_a_release_starts_the_collector_unseeded() {
  local download_outcome="" started="" failures=0
  start_test
  rm -rf "$TEST_STATE"/releases/*
  TEST_SCENARIO=collector-fails
  run_workflow "$HOURLY" run1
  download_outcome="$(step_outcome "Download latest release")"
  if [ "$download_outcome" != success ]; then
    echo "  Download latest release ended as ${download_outcome:-missing}:"
    steps_of
    awk -F'\t' '$2 == "Download latest release" { print NR }' "$RUN_DIR/steps" | while read -r n; do
      sed 's/^/    | /' "$RUN_DIR/log.$n"
    done
    failures=$((failures + 1))
  fi
  if ! grep -qx run1 "$TEST_STATE/collector-runs" 2> /dev/null; then
    echo "  the first run never started the collector"
    failures=$((failures + 1))
  else
    started="$(cat "$TEST_STATE/collector-seed.run1")"
    if [ "$started" != none ]; then
      echo "  the first run started from seed change number $started instead of none"
      failures=$((failures + 1))
    fi
  fi
  end_test
  [ "$failures" -eq 0 ]
}

# When jq fails while comparing the new and old maps, the change check must fail rather than report no change.
failed_digest_fails_the_run() {
  local seed_map check_outcome failures=0
  start_test
  seed_map="$(latest_release_folder)/assets/pics_depot_mappings.json"
  jq '.depotMappings["1000"] = 123' "$seed_map" > "$seed_map.next"
  mv "$seed_map.next" "$seed_map"
  TEST_SCENARIO=no-depot-change
  echo 42000500 > "$TEST_STATE/steam-change-number"
  run_workflow "$HOURLY" run1
  check_outcome="$(step_outcome "Check for changes")"
  if [ "$check_outcome" != failure ]; then
    echo "  Check for changes ended as ${check_outcome:-missing} instead of failure:"
    steps_of
    failures=$((failures + 1))
  fi
  if [ "$(cat "$RUN_DIR/job-status")" != failure ]; then
    echo "  job status was $(cat "$RUN_DIR/job-status") instead of failure"
    failures=$((failures + 1))
  fi
  end_test
  [ "$failures" -eq 0 ]
}

# An unreadable map from the latest release must fail the Download latest release step itself.
unreadable_latest_release_fails_the_download_step() {
  local seed_map download_outcome failures=0
  start_test
  seed_map="$(latest_release_folder)/assets/pics_depot_mappings.json"
  printf 'not json\n' > "$seed_map"
  TEST_SCENARIO=collector-fails
  run_workflow "$HOURLY" run1
  download_outcome="$(step_outcome "Download latest release")"
  if [ "$download_outcome" != failure ]; then
    echo "  Download latest release ended as ${download_outcome:-missing} instead of failure:"
    awk -F'\t' '$2 == "Download latest release" { print NR }' "$RUN_DIR/steps" | while read -r n; do
      sed 's/^/    | /' "$RUN_DIR/log.$n"
    done
    failures=$((failures + 1))
  fi
  end_test
  [ "$failures" -eq 0 ]
}

# A hung upload must be stopped by timeout 180 and retried: once succeeds with one public release,
# and three hung tries fail with no draft left.
hung_upload_is_tried_again_and_leaves_no_draft() {
  local fault label hang_count failures=0
  for fault in "upload hang" "upload hang-always"; do
    label="${fault// /-}"
    start_test
    TEST_SCENARIO=depot-change
    echo 42000500 > "$TEST_STATE/steam-change-number"
    echo "$fault" > "$TEST_STATE/fault"
    run_workflow "$HOURLY" "run1-$label"
    [ -s "$TEST_STATE/fault-failures" ] || runner_error "the $label run never called gh release upload:"$'\n'"$(steps_of)"
    if [ -s "$TEST_STATE/hang-finished" ]; then
      echo "  fault $label: nothing stopped the hung upload: $(head -n 1 "$TEST_STATE/hang-finished")"
      failures=$((failures + 1))
    fi
    if ! grep -qx $'upload\t180' "$TEST_STATE/hang-log" 2> /dev/null; then
      echo "  fault $label: upload did not run under timeout 180"
      failures=$((failures + 1))
    fi
    if [ "$fault" == "upload hang" ]; then
      if ! check_single_published_release "$label"; then
        failures=$((failures + 1))
      fi
    else
      hang_count=0
      [ ! -s "$TEST_STATE/hang-log" ] || hang_count="$(wc -l < "$TEST_STATE/hang-log")"
      if [ "$hang_count" -ne 3 ]; then
        echo "  fault $label: upload was tried $hang_count times instead of 3"
        failures=$((failures + 1))
      fi
      if [ "$(cat "$RUN_DIR/job-status")" != failure ]; then
        echo "  fault $label: job status was $(cat "$RUN_DIR/job-status") instead of failure"
        failures=$((failures + 1))
      fi
      if ! check_no_draft_left "$label"; then
        failures=$((failures + 1))
      fi
    fi
    end_test
  done
  [ "$failures" -eq 0 ]
}

# When publish succeeds on GitHub but every edit answer is lost or hangs, the run must succeed with the
# public release kept; when create creates a draft and hangs, retry must finish publishing with no draft left.
publish_with_every_answer_lost_succeeds() {
  local fault label verb failures=0
  for fault in "edit after-always" "edit hang-always" "create hang-always"; do
    label="${fault// /-}"
    verb="${fault%% *}"
    start_test
    TEST_SCENARIO=depot-change
    echo 42000500 > "$TEST_STATE/steam-change-number"
    echo "$fault" > "$TEST_STATE/fault"
    run_workflow "$HOURLY" "run1-$label"
    [ -s "$TEST_STATE/fault-failures" ] || runner_error "the $label run never called gh release $verb:"$'\n'"$(steps_of)"
    if [[ $fault == *hang-always ]]; then
      if [ -s "$TEST_STATE/hang-finished" ]; then
        echo "  fault $label: nothing stopped the hung $verb: $(head -n 1 "$TEST_STATE/hang-finished")"
        failures=$((failures + 1))
      fi
      if ! grep -qx "${verb}"$'\t30' "$TEST_STATE/hang-log" 2> /dev/null; then
        echo "  fault $label: $verb did not run under timeout 30"
        failures=$((failures + 1))
      fi
    fi
    if [ "$verb" == create ] && [ "$(grep -c "^create"$'\t'"run1-$label"$'\t' "$TEST_STATE/gh.log")" -ne 1 ]; then
      echo "  fault $label: create did not write the draft before hanging"
      failures=$((failures + 1))
    fi
    if ! check_single_published_release "$label"; then
      failures=$((failures + 1))
    fi
    if ! check_no_draft_left "$label"; then
      failures=$((failures + 1))
    fi
    end_test
  done
  [ "$failures" -eq 0 ]
}

# Cleanup deletes at most 50 of the workflow's own drafts by ID, keeping a person's drafts (tagged or not)
# and keeping a published release whose tag a draft shares.
cleanup_deletes_only_the_bots_drafts() {
  local seed_folder person_draft untagged_draft bot_draft shared_draft i folder
  local remaining_bot_drafts=0 failures=0
  start_test
  seed_folder="$(latest_release_folder)"
  for i in $(seq -w 1 51); do
    new_release "v2026.12.17-0000$i" "old bot draft $i" "notes" true "github-actions[bot]" > /dev/null
  done
  person_draft="$(new_release "v2026.12.18-080000" "person draft" "notes" true "maintainer")"
  untagged_draft="$(new_release "" "untagged draft" "notes" true "maintainer")"
  bot_draft="$(new_release "v2026.12.18-090000" "bot draft" "notes" true "github-actions[bot]")"
  shared_draft="$(new_release "$SEED_TAG" "shared draft" "notes" true "github-actions[bot]")"
  TEST_SCENARIO=depot-change
  echo 42000500 > "$TEST_STATE/steam-change-number"
  run_workflow "$HOURLY" run1
  if [ "$(cat "$RUN_DIR/job-status")" != success ]; then
    echo "  the run failed:"
    steps_of
    failures=$((failures + 1))
  fi
  if [ -d "$bot_draft" ]; then
    echo "  the workflow's own draft was not deleted"
    failures=$((failures + 1))
  fi
  if [ -d "$shared_draft" ]; then
    echo "  the workflow's draft sharing the seed tag was not deleted"
    failures=$((failures + 1))
  fi
  if [ ! -d "$person_draft" ]; then
    echo "  the person's draft was deleted"
    failures=$((failures + 1))
  fi
  if [ ! -d "$untagged_draft" ]; then
    echo "  the person's untagged draft was deleted"
    failures=$((failures + 1))
  fi
  if [ ! -d "$seed_folder" ] || is_draft "$seed_folder"; then
    echo "  the published seed release was deleted or changed"
    failures=$((failures + 1))
  fi
  for folder in $(release_folders); do
    if is_draft "$folder" && [ "$(cat "$folder/author")" == "github-actions[bot]" ]; then
      remaining_bot_drafts=$((remaining_bot_drafts + 1))
    fi
  done
  if [ "$remaining_bot_drafts" -ne 3 ]; then
    echo "  expected 3 bot drafts left after deleting 50 of 53, found $remaining_bot_drafts"
    failures=$((failures + 1))
  fi
  end_test
  [ "$failures" -eq 0 ]
}

# The weekly cron entry in the workflow must run the collector in --full mode with the seed release.
weekly_schedule_runs_the_full_mode() {
  local started failures=0
  if ! grep -qE "^[[:space:]]*- cron: ['\"]30 4 \* \* 0['\"]" "$WORKFLOW"; then
    echo "  workflow schedule does not contain cron '30 4 * * 0'"
    failures=$((failures + 1))
  fi
  start_test
  TEST_SCENARIO=collector-fails
  run_workflow "$WEEKLY" run1
  if ! grep -qx run1 "$TEST_STATE/collector-runs" 2> /dev/null; then
    echo "  the weekly run never started the collector:"
    steps_of
    failures=$((failures + 1))
  else
    if ! grep -qx -- --full "$TEST_STATE/collector-arguments.run1"; then
      echo "  the weekly run did not pass --full (got: $(tr '\n' ' ' < "$TEST_STATE/collector-arguments.run1"))"
      failures=$((failures + 1))
    fi
    started="$(cat "$TEST_STATE/collector-seed.run1")"
    if [ "$started" != "$SEED_CHANGE_NUMBER" ]; then
      echo "  the weekly run started from change number $started instead of $SEED_CHANGE_NUMBER"
      failures=$((failures + 1))
    fi
  fi
  end_test
  [ "$failures" -eq 0 ]
}

# A release lookup that fails on every try must fail the download step and stop before the collector.
failed_release_lookup_stops_before_the_collector() {
  local download_outcome attempts=0 failures=0
  start_test
  echo "list always" > "$TEST_STATE/fault"
  TEST_SCENARIO=collector-fails
  run_workflow "$HOURLY" run1
  [ ! -s "$TEST_STATE/fault-failures" ] || attempts="$(wc -l < "$TEST_STATE/fault-failures")"
  if [ "$attempts" -ne 3 ]; then
    echo "  release list was tried $attempts times instead of 3"
    failures=$((failures + 1))
  fi
  download_outcome="$(step_outcome "Download latest release")"
  if [ "$download_outcome" != failure ]; then
    echo "  Download latest release ended as ${download_outcome:-missing} instead of failure:"
    steps_of
    failures=$((failures + 1))
  fi
  if grep -qx run1 "$TEST_STATE/collector-runs" 2> /dev/null; then
    echo "  the collector ran after release lookup failed"
    failures=$((failures + 1))
  fi
  end_test
  [ "$failures" -eq 0 ]
}

# A draft without an asset that is newer than the seed must be skipped when looking up the latest release.
empty_draft_is_not_used_as_the_latest_release() {
  local download_outcome started failures=0
  start_test
  new_release "v2026.12.20-120000" "Empty draft" "notes" true "github-actions[bot]" > /dev/null
  TEST_SCENARIO=collector-fails
  run_workflow "$HOURLY" run1
  download_outcome="$(step_outcome "Download latest release")"
  if [ "$download_outcome" != success ]; then
    echo "  Download latest release ended as ${download_outcome:-missing}:"
    steps_of
    failures=$((failures + 1))
  fi
  if ! grep -qx run1 "$TEST_STATE/collector-runs" 2> /dev/null; then
    echo "  the run never started the collector"
    failures=$((failures + 1))
  else
    started="$(cat "$TEST_STATE/collector-seed.run1")"
    if [ "$started" != "$SEED_CHANGE_NUMBER" ]; then
      echo "  the run seeded from $started instead of $SEED_CHANGE_NUMBER"
      failures=$((failures + 1))
    fi
  fi
  end_test
  [ "$failures" -eq 0 ]
}

# Publishing keeps the newest 50 published releases and deletes older ones.
publish_keeps_the_newest_50_releases() {
  local i folder published_count=0 newest failures=0
  start_test
  rm -rf "$TEST_STATE"/releases/*
  for i in $(seq -w 1 52); do
    new_release "v2026.12.01-0000$i" "old release $i" "notes" false "github-actions[bot]" > /dev/null
  done
  folder="$(new_release "$SEED_TAG" "Steam Data Update - 2026-12-19" "seed" false "github-actions[bot]")"
  printf '%s' "$SEED_UPDATED" > "$folder/created"
  make_map "$SEED_DEPOTS" "$SEED_CHANGE_NUMBER" "$SEED_UPDATED" > "$folder/assets/pics_depot_mappings.json"
  TEST_SCENARIO=depot-change
  echo 42000500 > "$TEST_STATE/steam-change-number"
  run_workflow "$HOURLY" run1
  if [ "$(cat "$RUN_DIR/job-status")" != success ]; then
    echo "  the run failed:"
    steps_of
    failures=$((failures + 1))
  fi
  for folder in $(release_folders); do
    if ! is_draft "$folder"; then
      published_count=$((published_count + 1))
    fi
  done
  if [ "$published_count" -ne 50 ]; then
    echo "  expected 50 published releases after publish, found $published_count"
    failures=$((failures + 1))
  fi
  newest="$(latest_release_folder)"
  if [ "$(cat "$newest/tag")" == "$SEED_TAG" ] || ! cmp -s "$newest/assets/pics_depot_mappings.json" "$RUN_DIR/workspace/output/pics_depot_mappings.json"; then
    echo "  the latest published release $(cat "$newest/tag") does not hold this run's map"
    failures=$((failures + 1))
  fi
  for i in 01 02 03 04; do
    if release_folder "v2026.12.01-0000$i" > /dev/null; then
      echo "  old release v2026.12.01-0000$i was not deleted"
      failures=$((failures + 1))
    fi
  done
  end_test
  [ "$failures" -eq 0 ]
}

# The Sunday timer and a manual full run share one concurrency group and one name, every other run has the other
# group and name, and the collector gets the mode that goes with them. The lookup of runs needs its own permission.
full_runs_have_their_own_group_and_name() {
  local kind mode failures=0
  local -A names=() groups=()
  for kind in "$WEEKLY" "manual full" "$HOURLY" "manual incremental"; do
    mode=incremental
    [[ $kind != "$WEEKLY" && $kind != "manual full" ]] || mode=full
    start_test
    TEST_SCENARIO=collector-fails
    run_workflow "$kind" run1
    if ! grep -qx -- "--$mode" "$TEST_STATE/collector-arguments.run1"; then
      echo "  '$kind': the collector did not get --$mode"
      failures=$((failures + 1))
    fi
    names[$mode]="${names[$mode]:-$RUN_NAME}"
    groups[$mode]="${groups[$mode]:-$RUN_GROUP}"
    if [ -z "$RUN_NAME" ] || [ "$RUN_NAME" != "${names[$mode]}" ] || [ -z "$RUN_GROUP" ] || [ "$RUN_GROUP" != "${groups[$mode]}" ]; then
      echo "  '$kind': the run has the name '$RUN_NAME' and the group '$RUN_GROUP'; the other $mode run has '${names[$mode]}' and '${groups[$mode]}'"
      failures=$((failures + 1))
    fi
    if [ "$(read_value "$PARSED/wf.concurrency.cancel-in-progress")" != false ]; then
      echo "  '$kind': a new run cancels the one in progress"
      failures=$((failures + 1))
    fi
    if [ "$(read_value "$PARSED/wf.permissions.actions") $(read_value "$PARSED/wf.permissions.contents")" != "read write" ]; then
      echo "  '$kind': the token does not have actions: read and contents: write"
      failures=$((failures + 1))
    fi
    end_test
  done
  if [ "${names[full]}" == "${names[incremental]}" ] || [ "${groups[full]}" == "${groups[incremental]}" ]; then
    echo "  full runs and hourly runs share the name '${names[full]}' or the group '${groups[full]}'"
    failures=$((failures + 1))
  fi
  [ "$failures" -eq 0 ]
}

# The name GitHub lists for a full run, taken from the workflow. Needs a started test.
full_run_name() {
  local CTX_FILE="$TEST_TMP/name-context" PARSED="$TEST_TMP/name-parsed"
  mkdir -p "$PARSED"
  : > "$CTX_FILE"
  ctx_set github.event_name schedule
  ctx_set github.event.schedule "$WEEKLY"
  awk -v OUT="$PARSED" "$PARSE_AWK" "$WORKFLOW" || exit 2
  evaluate template "$(read_value "$PARSED/wf.run-name")"
}

# An hourly run that would publish while a full run is in progress, or after another run published, must publish
# nothing, leave no draft of its own, delete no older release or draft, say why in its summary and end well.
overtaken_hourly_run_publishes_nothing() {
  local case kind old_draft expected reason failures=0
  for case in full-in-progress newer-release first-release; do
    kind="$HOURLY"
    start_test
    TEST_SCENARIO=depot-change
    echo 42000500 > "$TEST_STATE/steam-change-number"
    old_draft="$(new_release "v2026.12.18-090000" "bot draft" "notes" true)"
    expected="v2026.12.20-100000"
    reason="newest release"
    case "$case" in
      full-in-progress)
        expected="$SEED_TAG"
        reason="full run"
        full_run_name > "$TEST_STATE/runs-in-progress" ;;
      newer-release)
        kind="manual incremental"
        echo "$expected" > "$TEST_STATE/release-during-run" ;;
      first-release)
        rm -rf "$(release_folder "$SEED_TAG")"
        TEST_SCENARIO=first-map
        echo "$expected" > "$TEST_STATE/release-during-run" ;;
    esac
    run_workflow "$kind" run1
    grep -q "^create"$'\t'"run1"$'\t' "$TEST_STATE/gh.log" || runner_error "the $case run made no draft:"$'\n'"$(steps_of)"
    if [ "$(cat "$RUN_DIR/job-status")" != success ]; then
      echo "  $case: the run failed:"
      steps_of
      failures=$((failures + 1))
    fi
    if [ "$(cat "$(latest_release_folder)/tag")" != "$expected" ]; then
      echo "  $case: the latest release is $(cat "$(latest_release_folder)/tag"), not $expected"
      failures=$((failures + 1))
    fi
    if [ ! -d "$old_draft" ] || [ "$(step_outcome "Delete old releases")" != skipped ]; then
      echo "  $case: the run that published nothing deleted older releases or drafts"
      failures=$((failures + 1))
    fi
    rm -rf "$old_draft"
    if ! check_no_draft_left "$case"; then
      failures=$((failures + 1))
    fi
    if ! grep -q "Changes Committed\*\*: false" "$RUN_DIR/summary.md" || ! grep "Nothing was published" "$RUN_DIR/summary.md" | grep -Fq "$reason"; then
      echo "  $case: the summary does not say that nothing was published because of '$reason':"
      sed 's/^/    | /' "$RUN_DIR/summary.md"
      failures=$((failures + 1))
    fi
    if ! cat "$RUN_DIR"/log.* | grep '^::notice::' | grep -Fq "$reason"; then
      echo "  $case: no notice names '$reason'"
      failures=$((failures + 1))
    fi
    end_test
  done
  [ "$failures" -eq 0 ]
}

# An hourly run asks first for a full run in progress and then for a newer release: a full run that ended before the
# first question has its release found by the second. A full run asks neither and publishes over both.
only_hourly_runs_ask_before_they_publish() {
  local kind asked expected failures=0
  for kind in "$HOURLY" "manual incremental" "$WEEKLY" "manual full"; do
    start_test
    TEST_SCENARIO=depot-change
    echo 42000500 > "$TEST_STATE/steam-change-number"
    expected="run1 runs,run1 newest,"
    # The other hourly run in progress is no reason to hold a list back.
    echo "Update PICS Depot Mappings" > "$TEST_STATE/runs-in-progress"
    if [[ $kind == "$WEEKLY" || $kind == "manual full" ]]; then
      expected=""
      full_run_name >> "$TEST_STATE/runs-in-progress"
      echo "v2026.12.20-100000" > "$TEST_STATE/release-during-run"
    fi
    run_workflow "$kind" run1
    asked="$(cat "$TEST_STATE/questions" 2> /dev/null | tr '\n' ',')"
    if [ "$asked" != "$expected" ]; then
      echo "  '$kind': the run asked '$asked' instead of '$expected'"
      failures=$((failures + 1))
    fi
    if [ "$(cat "$RUN_DIR/job-status")" != success ] \
      || ! cmp -s "$(latest_release_folder)/assets/pics_depot_mappings.json" "$RUN_DIR/workspace/output/pics_depot_mappings.json"; then
      echo "  '$kind': the run did not publish its map:"
      steps_of
      failures=$((failures + 1))
    fi
    if ! grep -q "Changes Committed\*\*: true" "$RUN_DIR/summary.md"; then
      echo "  '$kind': the summary does not say that the changes were published"
      failures=$((failures + 1))
    fi
    end_test
  done
  [ "$failures" -eq 0 ]
}

# A question that fails on every try must fail the publish step, with no release and no draft; one failed try is retried.
failed_question_before_publishing_fails_the_step() {
  local question failures=0
  for question in run-list newest; do
    start_test
    TEST_SCENARIO=depot-change
    echo 42000500 > "$TEST_STATE/steam-change-number"
    echo "$question always" > "$TEST_STATE/fault"
    run_workflow "$HOURLY" run1
    if [ "$(step_outcome "Create release with data file")" != failure ]; then
      echo "  $question: the publish step did not fail:"
      steps_of
      failures=$((failures + 1))
    fi
    if [ "$(cat "$TEST_STATE/fault-failures" 2> /dev/null | wc -l)" -ne 3 ]; then
      echo "  $question: the question was not asked 3 times"
      failures=$((failures + 1))
    fi
    if [ "$(cat "$(latest_release_folder)/tag")" != "$SEED_TAG" ]; then
      echo "  $question: the run published a release"
      failures=$((failures + 1))
    fi
    if ! check_no_draft_left "$question"; then
      failures=$((failures + 1))
    fi
    end_test

    start_test
    TEST_SCENARIO=depot-change
    echo 42000500 > "$TEST_STATE/steam-change-number"
    echo "$question before" > "$TEST_STATE/fault"
    run_workflow "$HOURLY" run1
    if [ -f "$TEST_STATE/fault" ]; then
      echo "  $question: the question was never asked"
      failures=$((failures + 1))
    fi
    if ! check_single_published_release "$question"; then
      failures=$((failures + 1))
    fi
    end_test
  done
  [ "$failures" -eq 0 ]
}

# Two runs that overlap must never share a tag, so a full run's tag ends in an even digit and any other in an odd one.
# The clock starts on a second of the wrong kind and moves on by one with each tag the step makes.
tags_of_full_and_hourly_runs_never_meet() {
  local kind second expected tag failures=0
  for kind in "$HOURLY" "manual incremental" "$WEEKLY" "manual full"; do
    second=18
    expected="v2026.12.25-100019"
    if [[ $kind == "$WEEKLY" || $kind == "manual full" ]]; then
      second=19
      expected="v2026.12.25-100020"
    fi
    start_test
    echo "$second" > "$TEST_STATE/clock"
    cat > "$TEST_TMP/bin/date" << 'EOF'
#!/usr/bin/env bash
if [ "$*" == '+%Y.%m.%d-%H%M%S' ]; then
  second="$(cat "$TEST_STATE/clock")"
  echo $((second + 1)) > "$TEST_STATE/clock"
  echo "2026.12.25-1000$second"
else
  command -p date "$@"
fi
EOF
    chmod +x "$TEST_TMP/bin/date"
    TEST_SCENARIO=depot-change
    echo 42000500 > "$TEST_STATE/steam-change-number"
    run_workflow "$kind" run1
    tag="$(cat "$(latest_release_folder)/tag")"
    if [ "$tag" != "$expected" ]; then
      echo "  '$kind': the release has the tag $tag instead of $expected"
      failures=$((failures + 1))
    fi
    end_test
  done
  [ "$failures" -eq 0 ]
}

# The draft of a run that still publishes is minutes old, so the cleanup deletes only drafts whose tag lies more than
# an hour back. A draft with another form of tag stays.
cleanup_keeps_the_draft_of_a_run_in_progress() {
  local fresh old other failures=0
  start_test
  fresh="$(new_release "v$(date -d '10 minutes ago' +'%Y.%m.%d-%H%M%S')" "fresh draft" "notes" true)"
  old="$(new_release "v$(date -d '2 hours ago' +'%Y.%m.%d-%H%M%S')" "old draft" "notes" true)"
  other="$(new_release "v1.0" "other draft" "notes" true)"
  TEST_SCENARIO=depot-change
  echo 42000500 > "$TEST_STATE/steam-change-number"
  run_workflow "$HOURLY" run1
  if [ "$(step_outcome "Delete old releases")" != success ]; then
    echo "  the cleanup did not succeed:"
    steps_of
    failures=$((failures + 1))
  fi
  if [ ! -d "$fresh" ]; then
    echo "  a draft of ten minutes was deleted"
    failures=$((failures + 1))
  fi
  if [ -d "$old" ]; then
    echo "  a draft of two hours was not deleted"
    failures=$((failures + 1))
  fi
  if [ ! -d "$other" ]; then
    echo "  a draft with another form of tag was deleted"
    failures=$((failures + 1))
  fi
  end_test
  [ "$failures" -eq 0 ]
}

main() {
  exec 3>&2
  local -a tests=("$@")
  if [ ${#tests[@]} -eq 0 ]; then
    tests=(failed_collector_run_summary_shows_no_seed_figures change_number_without_depot_change_reaches_the_next_run
      publish_survives_one_transient_failure rerun_attempt_change_number_reaches_the_next_run failed_publish_leaves_no_draft
      first_run_without_a_release_starts_the_collector_unseeded failed_digest_fails_the_run
      unreadable_latest_release_fails_the_download_step hung_upload_is_tried_again_and_leaves_no_draft
      publish_with_every_answer_lost_succeeds cleanup_deletes_only_the_bots_drafts
      weekly_schedule_runs_the_full_mode failed_release_lookup_stops_before_the_collector
      empty_draft_is_not_used_as_the_latest_release publish_keeps_the_newest_50_releases
      full_runs_have_their_own_group_and_name overtaken_hourly_run_publishes_nothing
      only_hourly_runs_ask_before_they_publish failed_question_before_publishing_fails_the_step
      tags_of_full_and_hourly_runs_never_meet cleanup_keeps_the_draft_of_a_run_in_progress)
  fi
  command -v jq > /dev/null || runner_error "jq is not installed"
  trap end_test EXIT
  local test failed=0
  for test in "${tests[@]}"; do
    echo "$test"
    if "$test"; then
      echo "Completed: $test"
    else
      echo "Failed: $test"
      failed=$((failed + 1))
    fi
  done
  echo "${#tests[@]} tests, $failed failed"
  [ "$failed" -eq 0 ]
}

if [ "${1:-}" == __fake ]; then
  tool="$2"
  shift 2
  case "$tool" in
    gh)
      GH_CALL="$*"
      trap record_published_without_asset EXIT
      fake_gh "$@" ;;
    dotnet) fake_dotnet "$@" ;;
    timeout) fake_timeout "$@" ;;
  esac
  exit $?
fi

main "$@"
