using System;
using System.Collections.Generic;

namespace kFSW.Core
{
    /// <summary>
    /// Object kind tag encoded alongside generational handles in <see cref="HandleTable"/>.
    /// </summary>
    public enum HandleKind : byte
    {
        None = 0,
        Part = 1,
        PartModule = 2,
        Body = 3,
        Vessel = 4,
        ManeuverNode = 5,
        VecDraw = 6,
    }

    /// <summary>
    /// Bounded generational handle table mapping 64-bit ABI handles (<c>generation &lt;&lt; 32 | index</c>)
    /// to managed host objects with O(1) allocation, lookup, and release.
    /// </summary>
    public sealed class HandleTable
    {
        public const int DefaultCapacity = 4096;
        public const int MaxCapacity = 65536;
        public const ulong InvalidHandle = 0UL;

        private struct Slot
        {
            public object? Target;
            public uint Generation;
            public HandleKind Kind;
        }

        private readonly struct PendingRelease
        {
            public readonly HandleKind Kind;
            public readonly object Target;

            public PendingRelease(HandleKind kind, object target)
            {
                Kind = kind;
                Target = target;
            }
        }

        private readonly Slot[] _slots;
        private readonly int[] _freeList;
        private int _freeTop;
        private int _count;
        private Action<HandleKind, object>? _onRelease;
        private Func<HandleKind, object, bool>? _validator;

        public HandleTable(int capacity = DefaultCapacity, Action<HandleKind, object>? onRelease = null)
        {
            if (capacity < 1 || capacity > MaxCapacity)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(capacity),
                    capacity,
                    $"Capacity must be between 1 and {MaxCapacity}.");
            }

            _slots = new Slot[capacity];
            _freeList = new int[capacity];
            for (int i = 0; i < capacity; i++)
            {
                _slots[i].Generation = 1u;
                _freeList[i] = capacity - 1 - i;
            }

            _freeTop = capacity;
            _count = 0;
            _onRelease = onRelease;
        }

        public int Capacity => _slots.Length;

        public int Count => _count;

        public void SetReleaseCallback(Action<HandleKind, object>? onRelease)
        {
            _onRelease = onRelease;
        }

        public void SetValidityCallback(Func<HandleKind, object, bool>? validator)
        {
            _validator = validator;
        }

        /// <summary>
        /// Allocates a generational u64 handle (index in low 32 bits, generation in high 32 bits, never 0).
        /// Returns <see cref="InvalidHandle"/> (0) if <paramref name="kind"/> is <see cref="HandleKind.None"/>,
        /// <paramref name="target"/> is <c>null</c>, or the table is full.
        /// </summary>
        public ulong Allocate(HandleKind kind, object target)
        {
            if (kind == HandleKind.None || target == null || _freeTop == 0)
            {
                return InvalidHandle;
            }

            int index = _freeList[--_freeTop];
            ref Slot slot = ref _slots[index];
            slot.Kind = kind;
            slot.Target = target;
            _count++;

            return ((ulong)slot.Generation << 32) | (uint)index;
        }

        /// <summary>
        /// Looks up a handle matching <paramref name="expectedKind"/> and <typeparamref name="T"/>.
        /// Returns <c>false</c> for 0, out-of-bounds, stale generation, wrong kind, or wrong type.
        /// </summary>
        public bool TryGet<T>(ulong handle, HandleKind expectedKind, out T? target) where T : class
        {
            if (expectedKind != HandleKind.None && TryResolveSlot(handle, out int index))
            {
                ref readonly Slot slot = ref _slots[index];
                if (slot.Kind == expectedKind && slot.Target is T typedTarget)
                {
                    target = typedTarget;
                    return true;
                }
            }

            target = null;
            return false;
        }

        public bool TryGetRaw(ulong handle, out HandleKind kind, out object? target)
        {
            if (TryResolveSlot(handle, out int index))
            {
                ref readonly Slot slot = ref _slots[index];
                kind = slot.Kind;
                target = slot.Target;
                return true;
            }

            kind = HandleKind.None;
            target = null;
            return false;
        }

        public bool TryGetKind(ulong handle, out HandleKind kind)
        {
            if (TryResolveSlot(handle, out int index))
            {
                kind = _slots[index].Kind;
                return true;
            }

            kind = HandleKind.None;
            return false;
        }

        public bool IsValid(ulong handle)
        {
            return TryResolveSlot(handle, out _);
        }

        /// <summary>
        /// Releases a handle. Increments slot generation (wrapping 0 -&gt; 1) and clears the slot
        /// before invoking the release callback for re-entrancy safety.
        /// </summary>
        public bool Release(ulong handle)
        {
            if (!TryResolveSlotRaw(handle, out int index))
            {
                return false;
            }

            HandleKind kind = _slots[index].Kind;
            object? target = _slots[index].Target;
            ClearSlot(index);

            if (target != null)
            {
                _onRelease?.Invoke(kind, target);
            }

            return true;
        }

        /// <summary>
        /// Returns <c>true</c> for vessel-scoped handle kinds (<see cref="HandleKind.Part"/>,
        /// <see cref="HandleKind.PartModule"/>, <see cref="HandleKind.Vessel"/>,
        /// <see cref="HandleKind.ManeuverNode"/>); <c>false</c> for <see cref="HandleKind.Body"/>,
        /// <see cref="HandleKind.VecDraw"/>, and <see cref="HandleKind.None"/>.
        /// </summary>
        public static bool IsVesselScoped(HandleKind kind)
        {
            switch (kind)
            {
                case HandleKind.Part:
                case HandleKind.PartModule:
                case HandleKind.Vessel:
                case HandleKind.ManeuverNode:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Releases all vessel-scoped handles (e.g. on docking or active vessel change).
        /// Invokes the release callback for each released handle and returns the count released.
        /// </summary>
        public int InvalidateVesselScoped()
        {
            return ReleaseMatching(vesselScopedOnly: true);
        }

        /// <summary>
        /// Releases all live handles (including <see cref="HandleKind.VecDraw"/> and <see cref="HandleKind.Body"/>).
        /// Invokes the release callback for each released handle and returns the count released.
        /// </summary>
        public int Clear()
        {
            return ReleaseMatching(vesselScopedOnly: false);
        }

        private bool TryResolveSlot(ulong handle, out int index)
        {
            if (!TryResolveSlotRaw(handle, out index))
            {
                return false;
            }

            Func<HandleKind, object, bool>? validator = _validator;
            if (validator != null)
            {
                ref readonly Slot slot = ref _slots[index];
                if (!ValidateTarget(validator, slot.Kind, slot.Target!))
                {
                    index = -1;
                    return false;
                }
            }

            return true;
        }

        private bool TryResolveSlotRaw(ulong handle, out int index)
        {
            if (handle != InvalidHandle)
            {
                uint rawIndex = (uint)handle;
                uint generation = (uint)(handle >> 32);
                if (generation != 0u && rawIndex < (uint)_slots.Length)
                {
                    int candidate = (int)rawIndex;
                    ref readonly Slot slot = ref _slots[candidate];
                    if (slot.Kind != HandleKind.None && slot.Target != null && slot.Generation == generation)
                    {
                        index = candidate;
                        return true;
                    }
                }
            }

            index = -1;
            return false;
        }

        private static bool ValidateTarget(Func<HandleKind, object, bool> validator, HandleKind kind, object target)
        {
            try
            {
                return validator(kind, target);
            }
            catch
            {
                return false;
            }
        }

        private void ClearSlot(int index)
        {
            ref Slot slot = ref _slots[index];
            slot.Target = null;
            slot.Kind = HandleKind.None;

            unchecked
            {
                uint nextGeneration = slot.Generation + 1u;
                slot.Generation = nextGeneration == 0u ? 1u : nextGeneration;
            }

            _freeList[_freeTop++] = index;
            _count--;
        }

        private int ReleaseMatching(bool vesselScopedOnly)
        {
            if (_count == 0)
            {
                return 0;
            }

            Action<HandleKind, object>? onRelease = _onRelease;
            List<PendingRelease>? pending = null;
            int released = 0;
            int remaining = _count;

            for (int i = 0; i < _slots.Length && remaining > 0; i++)
            {
                HandleKind kind = _slots[i].Kind;
                if (kind == HandleKind.None)
                {
                    continue;
                }

                remaining--;
                if (vesselScopedOnly && !IsVesselScoped(kind))
                {
                    continue;
                }

                object? target = _slots[i].Target;
                ClearSlot(i);
                released++;

                if (onRelease != null && target != null)
                {
                    pending ??= new List<PendingRelease>();
                    pending.Add(new PendingRelease(kind, target));
                }
            }

            if (onRelease != null && pending != null)
            {
                for (int i = 0; i < pending.Count; i++)
                {
                    try
                    {
                        onRelease(pending[i].Kind, pending[i].Target);
                    }
                    catch
                    {
                        // Continue releasing remaining entries so VecDraws and other resources never leak.
                    }
                }
            }

            return released;
        }
    }
}
