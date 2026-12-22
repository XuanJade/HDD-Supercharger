"""FD-159/160/162/165 regression tests for the standalone Python scripts (no disk writes)."""
import os
import random
import sys
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if ROOT not in sys.path:
    sys.path.insert(0, ROOT)

import smoke_stress as ss
import repro_bigread as bigread
import volume_lock_probe as vlp


class Fd159WriteGeometry(unittest.TestCase):
    def test_partial_and_cross_block_spans_exist_for_512e_and_4kn(self):
        self.assertTrue(ss.self_test_write_geometry())
        for sector in (512, 4096):
            block, align = ss.write_geometry(sector)
            self.assertLess(align, block)
            self.assertEqual(block % align, 0)
            partial = ss.write_span_for_kind(1, random.Random(7), 3, block, align)
            self.assertLessEqual(partial[0] % block + partial[1], block)
            self.assertLess(partial[1], block)
            cross = ss.write_span_for_kind(2, random.Random(7), 3, block, align)
            self.assertNotEqual(cross[0] // block, (cross[0] + cross[1] - 1) // block)

    def test_block_aligned_geometry_is_rejected(self):
        with self.assertRaises(ValueError):
            ss.write_span_for_kind(1, random.Random(1), 0, 4096, 4096)


class Fd160ReadFailure(unittest.TestCase):
    def test_oserror_is_counted_as_bad_and_not_passed(self):
        st = bigread.VerifyStats()
        st.record_read_error('target', OSError('simulated read error'))
        self.assertEqual(st.checked, 0)
        self.assertEqual(st.bad, 1)
        self.assertIn('不符', st.summary())
        self.assertNotIn('通过 0/0', st.summary())


class Fd162DestructiveConfirmation(unittest.TestCase):
    def test_non_iscsi_and_overwrite_need_distinct_strong_tokens(self):
        iscsi = ss.required_write_confirmation([ss.BUS_ISCSI], False)
        non = ss.required_write_confirmation([7], False)
        overwrite = ss.required_write_confirmation([7], True)
        self.assertEqual(iscsi, 'WRITE-SMOKE-TEST-FILE')
        self.assertNotEqual(non, iscsi)
        self.assertEqual(overwrite, 'OVERWRITE-NON-ISCSI-DISK')
        with self.assertRaises(ss.PreconditionError):
            ss.required_write_confirmation([], False)

    def test_wrong_or_missing_answer_aborts_and_exact_answer_passes(self):
        def wrong(_): return 'y'
        with self.assertRaises(ss.PreconditionError):
            ss.confirm_write_target('Z:\\', [7], True, 'test', reader=wrong)
        def right(_): return 'OVERWRITE-NON-ISCSI-DISK'
        ss.confirm_write_target('Z:\\', [7], True, 'test', reader=right)

    def test_protected_system_drive_is_rejected_before_prompt(self):
        system = os.environ.get('SystemDrive', 'C:')
        self.assertTrue(ss.is_protected_write_volume(system + '\\'))
        with self.assertRaises(ss.PreconditionError):
            ss.confirm_write_target(system + '\\', [ss.BUS_ISCSI], False, 'test', reader=lambda _: 'WRITE-SMOKE-TEST-FILE')


class Fd164WorkerCleanup(unittest.TestCase):
    def test_keyboard_interrupt_in_join_stops_and_joins_workers_before_raise(self):
        import threading
        stop = threading.Event()
        exited = threading.Event()
        def worker():
            try:
                while not stop.wait(0.01):
                    pass
            finally:
                exited.set()
        orig_join = threading.Thread.join
        calls = [0]
        def interrupted_join(self, timeout=None):
            calls[0] += 1
            if calls[0] == 1:
                raise KeyboardInterrupt()
            return orig_join(self, timeout)
        threading.Thread.join = interrupted_join
        try:
            with self.assertRaises(KeyboardInterrupt):
                ss.run_guarded([worker], stop)
        finally:
            threading.Thread.join = orig_join
        self.assertTrue(stop.is_set())
        self.assertTrue(exited.is_set())


class Fd165VolumeProbe(unittest.TestCase):
    def test_boot_volume_by_identity_and_alias(self):
        self.assertTrue(vlp.protected_volume_reason(os.environ.get('SystemDrive', 'C:')))
        roots = ['C:\\']
        def fake_guid(root):
            return 'GUID:SYSTEM' if root.upper().startswith(('C:', 'Z:')) else 'GUID:OTHER'
        self.assertIn('同一卷', vlp.protected_volume_reason('Z', roots=roots, guid_fn=fake_guid))
        self.assertEqual('', vlp.protected_volume_reason('Y', roots=roots, guid_fn=fake_guid))

    def test_only_recent_access_denied_retry_is_transient(self):
        old = vlp._last_unlocked_at
        try:
            vlp._last_unlocked_at = 99.5
            self.assertTrue(vlp.is_transient_remount_error(5, now=100.0))
            self.assertFalse(vlp.is_transient_remount_error(5, now=102.0))
            self.assertTrue(vlp.is_transient_remount_error(21, now=102.0))
            self.assertFalse(vlp.is_transient_remount_error(1, now=99.6))
        finally:
            vlp._last_unlocked_at = old

    def test_fixed_probe_names_are_gone(self):
        with open(os.path.join(ROOT, 'volume_lock_probe.py'), encoding='utf-8') as f:
            src = f.read()
        self.assertNotIn('os.path.join(root, "flydisk_lock_probe.bin")', src)
        self.assertNotIn('os.makedirs(probe_dir, exist_ok=True)', src)
        self.assertIn('open(probe_file, "xb")', src)
        self.assertIn('os.mkdir(probe_dir)', src)


if __name__ == '__main__':
    unittest.main(verbosity=2)
