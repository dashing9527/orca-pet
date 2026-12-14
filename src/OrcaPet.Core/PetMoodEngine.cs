using System;

namespace OrcaPet.Core
{
    /// <summary>
    /// Visual posture/mood of Orca Pet.
    /// Designed independently from Orca Pet's own desktop companion requirements:
    /// working, completed, waiting for human confirmation (raised hand), error alert,
    /// idle/waking transition, and sleeping with subtle desktop dimming.
    /// </summary>
    public enum PetMoodKind
    {
        Sleeping = 0,
        Idle = 1,
        Waking = 2,
        Working = 3,
        Completed = 4,
        WaitingConfirm = 5,
        Error = 6
    }

    /// <summary>
    /// Timing thresholds for Orca Pet's desktop posture transitions.
    /// </summary>
    public sealed class PetMoodConfig
    {
        public TimeSpan FinishSettleDelay { get; set; } = TimeSpan.FromMilliseconds(1200);
        public TimeSpan CompletedHold { get; set; } = TimeSpan.FromMilliseconds(3500);
        public TimeSpan ErrorHold { get; set; } = TimeSpan.FromMilliseconds(4000);
        public TimeSpan IdleToSleepDelay { get; set; } = TimeSpan.FromSeconds(10);
        public TimeSpan WakeTransition { get; set; } = TimeSpan.FromMilliseconds(700);
        /// <summary>
        /// Smooths downward transitions of the working visual intensity (1/2/3 sparks &amp; cadence)
        /// so parallel Orca agents finishing/restarting across turns do not cause distracting visual flicker.
        /// </summary>
        public TimeSpan WorkloadDropDelay { get; set; } = TimeSpan.FromSeconds(4);
    }

    /// <summary>
    /// Immutable view of the pet's current visual mood state consumed by the Avalonia renderer.
    /// </summary>
    public readonly struct PetMoodSnapshot : IEquatable<PetMoodSnapshot>
    {
        public PetMoodKind Mood { get; }
        public int WorkloadTier { get; }
        public int WaitingConfirmCount { get; }
        public bool IsConnected { get; }
        public bool IsDimmed { get; }

        public PetMoodSnapshot(
            PetMoodKind mood,
            int workloadTier,
            int waitingConfirmCount,
            bool isConnected,
            bool isDimmed)
        {
            Mood = mood;
            WorkloadTier = workloadTier;
            WaitingConfirmCount = waitingConfirmCount;
            IsConnected = isConnected;
            IsDimmed = isDimmed;
        }

        public bool Equals(PetMoodSnapshot other) =>
            Mood == other.Mood
            && WorkloadTier == other.WorkloadTier
            && WaitingConfirmCount == other.WaitingConfirmCount
            && IsConnected == other.IsConnected
            && IsDimmed == other.IsDimmed;

        public override bool Equals(object obj) => obj is PetMoodSnapshot other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine((int)Mood, WorkloadTier, WaitingConfirmCount, IsConnected, IsDimmed);

        public static bool operator ==(PetMoodSnapshot left, PetMoodSnapshot right) => left.Equals(right);
        public static bool operator !=(PetMoodSnapshot left, PetMoodSnapshot right) => !left.Equals(right);
    }

    /// <summary>
    /// Orca Pet's own desktop posture controller.
    /// Written solely from Orca Pet's product requirements (4-state feedback, persistent raised-hand
    /// confirmation, brief finish settle delay for multi-turn agent loops, and gentle sleep dimming),
    /// without deriving from or mirroring any external project's implementation.
    /// </summary>
    public sealed class PetMoodEngine
    {
        private readonly PetMoodConfig _config;

        private int _runningCount;
        private int _waitingConfirmCount;
        private bool _isConnected = true;
        private bool _isHovered;

        private bool _clockInitialized;
        private DateTime _idleStartedUtc;
        private DateTime? _finishSettleUntilUtc;
        private DateTime? _completedUntilUtc;
        private DateTime? _errorUntilUtc;
        private DateTime? _wakeUntilUtc;
        private int _displayedWorkloadTier;
        private DateTime? _workloadDropEligibleUtc;

        public PetMoodSnapshot Current { get; private set; }

        public PetMoodEngine(PetMoodConfig config = null)
        {
            _config = config ?? new PetMoodConfig();
            Current = new PetMoodSnapshot(PetMoodKind.Idle, 0, 0, true, false);
        }

        /// <summary>
        /// Atomically applies the latest Orca snapshot signals and optional edge triggers (clean finish / error).
        /// </summary>
        public PetMoodSnapshot ApplySnapshot(
            int runningCount,
            int waitingConfirmCount,
            bool isConnected,
            bool isHovered,
            bool triggerCleanFinish,
            bool triggerError,
            DateTime utcNow)
        {
            InitClockIfNeeded(utcNow);

            _isConnected = isConnected;
            _isHovered = isHovered;

            if (!isConnected)
            {
                _runningCount = 0;
                _waitingConfirmCount = 0;
                _finishSettleUntilUtc = null;
            }
            else
            {
                _runningCount = Math.Max(0, runningCount);
                _waitingConfirmCount = Math.Max(0, waitingConfirmCount);

                if (_runningCount > 0)
                {
                    _finishSettleUntilUtc = null;
                }
            }

            if (triggerError)
            {
                _finishSettleUntilUtc = null;
                _completedUntilUtc = null;
                _wakeUntilUtc = null;
                _errorUntilUtc = utcNow + _config.ErrorHold;
                _idleStartedUtc = utcNow;
            }
            else if (triggerCleanFinish && isConnected && _runningCount == 0)
            {
                if (_config.FinishSettleDelay <= TimeSpan.Zero)
                {
                    StartCompleted(utcNow);
                }
                else
                {
                    _finishSettleUntilUtc = utcNow + _config.FinishSettleDelay;
                }
            }

            if (isHovered)
            {
                _idleStartedUtc = utcNow;
            }

            return Recompute(utcNow);
        }

        public PetMoodSnapshot SetHovered(bool isHovered, DateTime utcNow)
        {
            InitClockIfNeeded(utcNow);
            _isHovered = isHovered;
            if (isHovered)
            {
                _idleStartedUtc = utcNow;
            }
            return Recompute(utcNow);
        }

        public PetMoodSnapshot RecordUserTouch(DateTime utcNow)
        {
            InitClockIfNeeded(utcNow);
            _idleStartedUtc = utcNow;
            return Recompute(utcNow);
        }

        public PetMoodSnapshot Tick(DateTime utcNow)
        {
            InitClockIfNeeded(utcNow);
            return Recompute(utcNow);
        }

        private void InitClockIfNeeded(DateTime utcNow)
        {
            if (_clockInitialized) return;
            _clockInitialized = true;
            _idleStartedUtc = utcNow;
        }

        private void StartCompleted(DateTime utcNow)
        {
            if (_errorUntilUtc.HasValue && utcNow < _errorUntilUtc.Value)
                return;
            _completedUntilUtc = utcNow + _config.CompletedHold;
            _idleStartedUtc = utcNow;
        }

        private PetMoodSnapshot Recompute(DateTime utcNow)
        {
            if (_errorUntilUtc.HasValue && utcNow >= _errorUntilUtc.Value)
                _errorUntilUtc = null;
            if (_completedUntilUtc.HasValue && utcNow >= _completedUntilUtc.Value)
                _completedUntilUtc = null;

            if (_finishSettleUntilUtc.HasValue)
            {
                if (!_isConnected || _runningCount > 0 || _errorUntilUtc.HasValue)
                {
                    _finishSettleUntilUtc = null;
                }
                else if (utcNow >= _finishSettleUntilUtc.Value)
                {
                    _finishSettleUntilUtc = null;
                    StartCompleted(utcNow);
                }
            }

            PetMoodKind desired = SelectPrimaryMood(utcNow);
            bool isUrgent = desired == PetMoodKind.Error || desired == PetMoodKind.WaitingConfirm;

            if (desired != PetMoodKind.Idle || _isHovered)
            {
                _idleStartedUtc = utcNow;
            }
            else if (utcNow - _idleStartedUtc >= _config.IdleToSleepDelay)
            {
                desired = PetMoodKind.Sleeping;
            }

            bool wasSleeping = Current.Mood == PetMoodKind.Sleeping;
            if (wasSleeping && desired != PetMoodKind.Sleeping && !isUrgent && _config.WakeTransition > TimeSpan.Zero)
            {
                _wakeUntilUtc = utcNow + _config.WakeTransition;
            }

            if (desired == PetMoodKind.Sleeping || isUrgent || (_wakeUntilUtc.HasValue && utcNow >= _wakeUntilUtc.Value))
            {
                _wakeUntilUtc = null;
            }

            PetMoodKind effectiveMood = _wakeUntilUtc.HasValue ? PetMoodKind.Waking : desired;
            int workloadTier = ResolveSmoothedWorkloadTier(effectiveMood, utcNow);
            bool isDimmed = effectiveMood == PetMoodKind.Sleeping && !_isHovered;

            Current = new PetMoodSnapshot(effectiveMood, workloadTier, _waitingConfirmCount, _isConnected, isDimmed);
            return Current;
        }

        private int ResolveSmoothedWorkloadTier(PetMoodKind effectiveMood, DateTime utcNow)
        {
            if (effectiveMood != PetMoodKind.Working)
            {
                _displayedWorkloadTier = 0;
                _workloadDropEligibleUtc = null;
                return 0;
            }

            int rawTier = Math.Clamp(_runningCount, 1, 3);
            if (_displayedWorkloadTier == 0 || rawTier >= _displayedWorkloadTier || _config.WorkloadDropDelay <= TimeSpan.Zero)
            {
                _displayedWorkloadTier = rawTier;
                _workloadDropEligibleUtc = null;
                return _displayedWorkloadTier;
            }

            if (!_workloadDropEligibleUtc.HasValue)
            {
                _workloadDropEligibleUtc = utcNow + _config.WorkloadDropDelay;
                return _displayedWorkloadTier;
            }

            if (utcNow >= _workloadDropEligibleUtc.Value)
            {
                _displayedWorkloadTier = rawTier;
                _workloadDropEligibleUtc = null;
            }
            return _displayedWorkloadTier;
        }

        private PetMoodKind SelectPrimaryMood(DateTime utcNow)
        {
            if (_errorUntilUtc.HasValue && utcNow < _errorUntilUtc.Value)
                return PetMoodKind.Error;
            if (_waitingConfirmCount > 0)
                return PetMoodKind.WaitingConfirm;
            if (_completedUntilUtc.HasValue && utcNow < _completedUntilUtc.Value)
                return PetMoodKind.Completed;
            if (_runningCount > 0)
                return PetMoodKind.Working;
            return PetMoodKind.Idle;
        }
    }
}
