"""What's new and the device count of the app."""
import json
import re

from test_device_pick import load


def test_this_version_has_its_entry(monkeypatch, tmp_path):
    monkeypatch.setenv("XDG_CONFIG_HOME", str(tmp_path))
    app = load("internal-keyboard", tmp_path, monkeypatch)
    shown = app.releases()
    assert shown[0]["version"] == app.VERSION and len(shown) == 4
    for release in shown:
        assert re.fullmatch(r"\d{4}-\d\d-\d\d", release["date"])
        assert all(kind in ("New", "Improved", "Fixed", "Removed") and text for kind, text in release["changes"])


def test_opens_once_and_is_tagged_for_three_days(monkeypatch, tmp_path):
    monkeypatch.setenv("XDG_CONFIG_HOME", str(tmp_path))
    app = load("internal-keyboard", tmp_path, monkeypatch)
    app.save_settings({"auto_on_seconds": 60})
    assert app.first_start_of_version(now=1000) and not app.first_start_of_version(now=2000)
    assert app.load_settings()["auto_on_seconds"] == 60
    assert app.show_new_tags(now=1000 + 3 * 86400 - 1) and not app.show_new_tags(now=1000 + 3 * 86400)
