#!/usr/bin/env python3
"""Post (or update) a sticky coverage comment on a pull request.

The comment is identified by an HTML marker and the github-actions
bot author, so repeated pushes update the same comment instead of
piling up new ones.

Failures here never fail the workflow: on pull requests from forks
the token is read-only and commenting is expected to fail. A missing
summary (coverage collection broke before the checker ran) is posted
as a gate failure so stale numbers do not look current. The coverage
gate itself runs in the build job and still fails CI as before.
"""

import json
import os
import subprocess
import sys

MARKER = "<!-- pipingserver-coverage -->"
BOT_LOGIN = "github-actions[bot]"


def build_body(summary_markdown, head_sha, run_url):
    footer = []
    if head_sha:
        footer.append(f"Commit `{head_sha[:7]}`")
    if run_url:
        footer.append(f"[workflow run]({run_url})")
    body = MARKER + "\n" + summary_markdown.rstrip() + "\n"
    if footer:
        body += "\n" + " · ".join(footer) + "\n"
    # GitHub rejects comment bodies over 65,536 characters.
    max_length = 60_000
    if len(body) > max_length:
        body = body[:max_length] + "\n\n(truncated)\n"
    return body


def find_sticky_comment_id(comments):
    """Return the id of our previous coverage comment, if any.

    Only comments by the Actions bot carrying the marker count, so a
    human quoting the marker is never overwritten. The last match
    wins in case duplicates somehow exist.
    """
    found = None
    for comment in comments:
        author = (comment.get("user") or {}).get("login")
        if author == BOT_LOGIN and (comment.get("body") or "").lstrip().startswith(MARKER):
            found = comment.get("id")
    return found


def gh_api(args, payload=None):
    result = subprocess.run(
        ["gh", "api", *args],
        input=json.dumps(payload) if payload is not None else None,
        capture_output=True, text=True, encoding="utf-8")
    if result.returncode != 0:
        raise RuntimeError(
            f"gh api {' '.join(args)} failed: {result.stderr.strip()}")
    return result.stdout


def list_comments(repo, pr_number):
    # --paginate with a jq filter that keeps one JSON array per page;
    # flatten them here.
    output = gh_api([
        f"repos/{repo}/issues/{pr_number}/comments?per_page=100",
        "--paginate",
        "--jq", "[.[] | {id, body, user: {login: .user.login}}]",
    ])
    return parse_comment_pages(output)


def parse_comment_pages(output):
    # One JSON array per page, separated by "\n". split("\n"), not
    # splitlines(): the latter also splits on U+2028/U+2029/U+0085,
    # which can appear raw inside comment bodies in the JSON.
    comments = []
    for chunk in output.split("\n"):
        chunk = chunk.strip()
        if chunk:
            comments.extend(json.loads(chunk))
    return comments


def main():
    summary_path = os.environ.get("COVERAGE_SUMMARY", "TestResults/summary.md")
    repo = os.environ.get("GITHUB_REPOSITORY", "")
    pr_number = os.environ.get("PR_NUMBER", "")
    if not repo or not pr_number:
        print("::warning::GITHUB_REPOSITORY / PR_NUMBER not set; "
              "skipping coverage comment")
        return 0
    try:
        with open(summary_path, encoding="utf-8") as fh:
            summary = fh.read()
    except OSError:
        summary = ""
    if not summary.strip():
        if os.environ.get("BUILD_RESULT") == "success":
            # The gate passed but the artifact did not arrive
            # (transient download failure); do not overwrite a good
            # comment with a false failure.
            print("::warning::build succeeded but no coverage summary; "
                  "skipping coverage comment")
            return 0
        # Replace any previous comment rather than leaving stale
        # numbers from an earlier commit looking current.
        summary = ("## Coverage\n\n**Gate: ❌ failed**\n\n"
                   "Coverage summary was not produced; see the "
                   "workflow run for details.\n")

    body = build_body(summary, os.environ.get("HEAD_SHA", ""),
                      os.environ.get("RUN_URL", ""))
    try:
        comment_id = find_sticky_comment_id(list_comments(repo, pr_number))
        if comment_id is not None:
            gh_api(["--method", "PATCH",
                    f"repos/{repo}/issues/comments/{comment_id}",
                    "--input", "-"], payload={"body": body})
            print(f"updated coverage comment {comment_id} on PR #{pr_number}")
        else:
            gh_api(["--method", "POST",
                    f"repos/{repo}/issues/{pr_number}/comments?per_page=100",
                    "--input", "-"], payload={"body": body})
            print(f"created coverage comment on PR #{pr_number}")
    except (RuntimeError, ValueError, OSError) as error:
        # Fork PRs have a read-only token; do not fail CI for that.
        print(f"::warning::could not post coverage comment: {error}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
