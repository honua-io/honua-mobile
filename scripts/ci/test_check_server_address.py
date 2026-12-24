from pathlib import Path
import subprocess
import sys
import unittest

ROOT = Path(__file__).resolve().parents[2]
CHECK = ROOT / "scripts/ci/check_server_address.py"
DISTRIBUTION_WORKFLOWS = ("ios-testflight.yml", "android-internal-distribution.yml")


def check(address: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run([sys.executable, CHECK, address], capture_output=True, text=True, check=False)


class ServerAddressTests(unittest.TestCase):
    def test_accepts_the_https_address_of_a_server(self) -> None:
        for address in ("https://honua.example.com", "https://honua.example.com:8443/maps/", "https://10.0.0.5", "https://maps-1.example.com.", "https://my_maps.example.com", "https://[::1]:8443"):
            with self.subTest(address):
                self.assertEqual(0, check(address).returncode, check(address).stdout)

    def test_refuses_anything_else(self) -> None:
        refused = (
            "", "  ", "honua.example.com", "http://honua.example.com", "https://", "https:///maps", " https://honua.example.com",
            "https://user:password@honua.example.com", "https://honua.example.com?key=1", "https://honua.example.com#maps",
            "https://honua.example.com:port", "https://honua example.com",
            "https://.", "https://honua\\example.com", "https://honua.example.com?", "https://honua.example.com#",
            "https://<your-server>", "https://${SERVER}", "https://honua..example.com", "https://.honua.example.com",
            "https://honua.example.com,", "https://https://honua.example.com", "https://honua.example.com:", "https://-honua.example.com",
            "https://999.0.0.1", "https://[1.2.3.4]", "https://honua.example.com:99999", "https://[::1",
        )
        for address in refused:
            with self.subTest(address):
                result = check(address)
                self.assertEqual(1, result.returncode)
                self.assertIn("::error::", result.stdout)
                self.assertNotIn("password", result.stdout)

    def test_distribution_workflows_check_the_address_before_anything_is_built(self) -> None:
        for name in DISTRIBUTION_WORKFLOWS:
            with self.subTest(name):
                workflow = (ROOT / ".github/workflows" / name).read_text("utf-8")
                self.assertIn('python3 scripts/ci/check_server_address.py "${SERVER_ADDRESS}"', workflow)
                self.assertLess(workflow.index("check_server_address.py"), workflow.index("dotnet "))


if __name__ == "__main__":
    unittest.main()
