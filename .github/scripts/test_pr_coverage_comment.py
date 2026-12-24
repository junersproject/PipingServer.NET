#!/usr/bin/env python3
"""Unit tests for pr_coverage_comment.py (run: python3 -m unittest discover -s .github/scripts -p 'test_*.py')."""

import unittest

from pr_coverage_comment import (
    MARKER, build_body, find_sticky_comment_id, parse_comment_pages)


def comment(cid, login, body):
    return {"id": cid, "user": {"login": login}, "body": body}


class BuildBodyTests(unittest.TestCase):
    def test_marker_and_summary_and_footer(self):
        body = build_body("## Coverage\n\ntable\n", "abcdef1234567",
                          "https://example.invalid/run/1")
        self.assertTrue(body.startswith(MARKER + "\n## Coverage"))
        self.assertIn("Commit `abcdef1`", body)
        self.assertIn("[workflow run](https://example.invalid/run/1)", body)

    def test_no_footer_without_sha_or_url(self):
        body = build_body("## Coverage\n", "", "")
        self.assertEqual(body, MARKER + "\n## Coverage\n")


class FindStickyCommentTests(unittest.TestCase):
    def test_finds_bot_comment_with_marker(self):
        comments = [
            comment(1, "someone", "hello"),
            comment(2, "github-actions[bot]", MARKER + "\n## Coverage"),
        ]
        self.assertEqual(find_sticky_comment_id(comments), 2)

    def test_ignores_human_quoting_marker(self):
        comments = [comment(1, "someone", MARKER + "\nquoted")]
        self.assertIsNone(find_sticky_comment_id(comments))

    def test_ignores_other_bot_comments(self):
        comments = [comment(1, "github-actions[bot]", "other report")]
        self.assertIsNone(find_sticky_comment_id(comments))

    def test_last_duplicate_wins(self):
        comments = [
            comment(1, "github-actions[bot]", MARKER),
            comment(2, "github-actions[bot]", MARKER),
        ]
        self.assertEqual(find_sticky_comment_id(comments), 2)

    def test_empty(self):
        self.assertIsNone(find_sticky_comment_id([]))


class ParseCommentPagesTests(unittest.TestCase):
    def test_multiple_pages(self):
        output = '[{"id": 1}]\n[{"id": 2}]\n'
        self.assertEqual(
            [c["id"] for c in parse_comment_pages(output)], [1, 2])

    def test_unicode_line_separator_in_body(self):
        # U+2028 appears raw in gh's JSON output; it must not be
        # treated as a page separator.
        output = '[{"id": 1, "body": "a\u2028b"}]\n'
        comments = parse_comment_pages(output)
        self.assertEqual(comments[0]["body"], "a\u2028b")


if __name__ == "__main__":
    unittest.main()
