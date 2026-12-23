using System;
using System.Collections.Generic;
using kFSW.Core;
using Xunit;

namespace kWASM.Tests
{
    public sealed class HandleTableTests
    {
        private sealed class DummyBase { }
        private sealed class DummyOther { }

        [Fact]
        public void ConstantsAndConstructorBounds()
        {
            Assert.Equal(4096, HandleTable.DefaultCapacity);
            Assert.Equal(65536, HandleTable.MaxCapacity);
            Assert.Equal(0UL, HandleTable.InvalidHandle);

            var defaultTable = new HandleTable();
            Assert.Equal(HandleTable.DefaultCapacity, defaultTable.Capacity);
            Assert.Equal(0, defaultTable.Count);

            var minTable = new HandleTable(1);
            Assert.Equal(1, minTable.Capacity);

            var maxTable = new HandleTable(HandleTable.MaxCapacity);
            Assert.Equal(HandleTable.MaxCapacity, maxTable.Capacity);

            Assert.Throws<ArgumentOutOfRangeException>(() => new HandleTable(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new HandleTable(-10));
            Assert.Throws<ArgumentOutOfRangeException>(() => new HandleTable(HandleTable.MaxCapacity + 1));
        }

        [Fact]
        public void InvalidAndOutOfBoundsHandlesAreRejectedEverywhere()
        {
            var table = new HandleTable(4);
            _ = table.Allocate(HandleKind.Part, new object());

            ulong[] badHandles =
            {
                HandleTable.InvalidHandle,
                1UL,                                        // generation == 0, index == 1
                (1UL << 32) | 4UL,                          // index == Capacity (OOB)
                (1UL << 32) | 0xFFFF_FFFFUL,                // huge index (OOB)
                (1UL << 32) | 2UL,                          // unallocated slot
            };

            foreach (ulong bad in badHandles)
            {
                Assert.False(table.IsValid(bad));
                Assert.False(table.Release(bad));
                Assert.False(table.TryGetKind(bad, out HandleKind kind));
                Assert.Equal(HandleKind.None, kind);
                Assert.False(table.TryGetRaw(bad, out HandleKind rawKind, out object? rawTarget));
                Assert.Equal(HandleKind.None, rawKind);
                Assert.Null(rawTarget);
                Assert.False(table.TryGet<object>(bad, HandleKind.Part, out object? typed));
                Assert.Null(typed);
            }
        }

        [Fact]
        public void AllocateRejectsNoneKindAndNullTarget()
        {
            var table = new HandleTable(4);

            Assert.Equal(HandleTable.InvalidHandle, table.Allocate(HandleKind.None, new object()));
            Assert.Equal(HandleTable.InvalidHandle, table.Allocate(HandleKind.Part, null!));
            Assert.Equal(0, table.Count);
        }

        [Fact]
        public void LifecycleWorksAcrossAllHandleKinds()
        {
            var released = new List<(HandleKind Kind, object Target)>();
            var table = new HandleTable(16, (kind, target) => released.Add((kind, target)));

            HandleKind[] kinds =
            {
                HandleKind.Part,
                HandleKind.PartModule,
                HandleKind.Body,
                HandleKind.Vessel,
                HandleKind.ManeuverNode,
                HandleKind.VecDraw,
            };

            var handles = new ulong[kinds.Length];
            var objects = new DummyBase[kinds.Length];

            for (int i = 0; i < kinds.Length; i++)
            {
                objects[i] = new DummyBase();
                handles[i] = table.Allocate(kinds[i], objects[i]);

                Assert.NotEqual(HandleTable.InvalidHandle, handles[i]);
                Assert.Equal((uint)i, (uint)handles[i]);
                Assert.Equal(1u, (uint)(handles[i] >> 32));
                Assert.Equal(i + 1, table.Count);

                Assert.True(table.IsValid(handles[i]));
                Assert.True(table.TryGetKind(handles[i], out HandleKind actualKind));
                Assert.Equal(kinds[i], actualKind);
                Assert.True(table.TryGetRaw(handles[i], out HandleKind rawKind, out object? rawTarget));
                Assert.Equal(kinds[i], rawKind);
                Assert.Same(objects[i], rawTarget);
                Assert.True(table.TryGet<DummyBase>(handles[i], kinds[i], out DummyBase? typed));
                Assert.Same(objects[i], typed);
            }

            for (int i = 0; i < kinds.Length; i++)
            {
                Assert.True(table.Release(handles[i]));
                Assert.False(table.IsValid(handles[i]));
                Assert.Equal(kinds.Length - i - 1, table.Count);
            }

            Assert.Equal(kinds.Length, released.Count);
            for (int i = 0; i < kinds.Length; i++)
            {
                Assert.Equal(kinds[i], released[i].Kind);
                Assert.Same(objects[i], released[i].Target);
            }
        }

        [Fact]
        public void StaleGenerationIsDetectedAfterSlotReuse()
        {
            var table = new HandleTable(1);
            var firstObj = new DummyBase();
            var secondObj = new DummyBase();

            ulong h1 = table.Allocate(HandleKind.Part, firstObj);
            Assert.Equal((1UL << 32) | 0UL, h1);
            Assert.True(table.Release(h1));

            ulong h2 = table.Allocate(HandleKind.Vessel, secondObj);
            Assert.Equal((2UL << 32) | 0UL, h2);
            Assert.NotEqual(h1, h2);

            // Old handle must fail all lookups and release against the reused slot.
            Assert.False(table.IsValid(h1));
            Assert.False(table.TryGet<DummyBase>(h1, HandleKind.Part, out DummyBase? stale1));
            Assert.Null(stale1);
            Assert.False(table.TryGet<DummyBase>(h1, HandleKind.Vessel, out DummyBase? stale2));
            Assert.Null(stale2);
            Assert.False(table.TryGetRaw(h1, out _, out _));
            Assert.False(table.TryGetKind(h1, out _));
            Assert.False(table.Release(h1));

            // New handle remains live and resolves to secondObj.
            Assert.True(table.IsValid(h2));
            Assert.True(table.TryGet<DummyBase>(h2, HandleKind.Vessel, out DummyBase? live));
            Assert.Same(secondObj, live);
        }

        [Fact]
        public void DoubleReleaseReturnsFalseAndInvokesCallbackOnce()
        {
            int callbacks = 0;
            var table = new HandleTable(4, (_, _) => callbacks++);

            ulong handle = table.Allocate(HandleKind.Body, new object());
            Assert.True(table.Release(handle));
            Assert.False(table.Release(handle));

            Assert.Equal(1, callbacks);
            Assert.Equal(0, table.Count);
        }

        [Fact]
        public void WrongKindOrWrongGenericTypeReturnsFalse()
        {
            var table = new HandleTable(4);
            var obj = new DummyBase();
            ulong handle = table.Allocate(HandleKind.Part, obj);

            Assert.False(table.TryGet<DummyBase>(handle, HandleKind.Vessel, out DummyBase? wrongKind));
            Assert.Null(wrongKind);

            Assert.False(table.TryGet<DummyBase>(handle, HandleKind.None, out DummyBase? noneKind));
            Assert.Null(noneKind);

            Assert.False(table.TryGet<DummyOther>(handle, HandleKind.Part, out DummyOther? wrongType));
            Assert.Null(wrongType);
        }

        [Fact]
        public void CapacitySaturationAndRecovery()
        {
            var table = new HandleTable(3);
            ulong h0 = table.Allocate(HandleKind.Part, new object());
            ulong h1 = table.Allocate(HandleKind.Part, new object());
            ulong h2 = table.Allocate(HandleKind.Part, new object());

            Assert.NotEqual(HandleTable.InvalidHandle, h0);
            Assert.NotEqual(HandleTable.InvalidHandle, h1);
            Assert.NotEqual(HandleTable.InvalidHandle, h2);
            Assert.Equal(3, table.Count);

            // Saturated table rejects allocation with InvalidHandle.
            Assert.Equal(HandleTable.InvalidHandle, table.Allocate(HandleKind.Part, new object()));
            Assert.Equal(3, table.Count);

            // Releasing one frees a slot for reuse.
            Assert.True(table.Release(h1));
            Assert.Equal(2, table.Count);

            ulong h3 = table.Allocate(HandleKind.VecDraw, new object());
            Assert.NotEqual(HandleTable.InvalidHandle, h3);
            Assert.Equal(3, table.Count);
            Assert.True(table.IsValid(h3));
            Assert.False(table.IsValid(h1));
        }

        [Fact]
        public void RepeatedAllocateAndReleaseAdvancesGenerationCleanly()
        {
            var table = new HandleTable(1);
            var obj = new object();
            ulong previous = HandleTable.InvalidHandle;

            for (int i = 1; i <= 10000; i++)
            {
                ulong current = table.Allocate(HandleKind.ManeuverNode, obj);
                Assert.NotEqual(HandleTable.InvalidHandle, current);
                Assert.Equal(0u, (uint)current);
                Assert.Equal((uint)i, (uint)(current >> 32));
                if (previous != HandleTable.InvalidHandle)
                {
                    Assert.False(table.IsValid(previous));
                }

                Assert.True(table.Release(current));
                previous = current;
            }

            Assert.Equal(0, table.Count);
        }

        [Fact]
        public void IsVesselScopedClassificationMatchesContract()
        {
            Assert.True(HandleTable.IsVesselScoped(HandleKind.Part));
            Assert.True(HandleTable.IsVesselScoped(HandleKind.PartModule));
            Assert.True(HandleTable.IsVesselScoped(HandleKind.Vessel));
            Assert.True(HandleTable.IsVesselScoped(HandleKind.ManeuverNode));

            Assert.False(HandleTable.IsVesselScoped(HandleKind.Body));
            Assert.False(HandleTable.IsVesselScoped(HandleKind.VecDraw));
            Assert.False(HandleTable.IsVesselScoped(HandleKind.None));
        }

        [Fact]
        public void InvalidateVesselScopedReleasesOnlyVesselHandlesAndPreservesBodyAndVecDraw()
        {
            var released = new List<(HandleKind Kind, object Target)>();
            var table = new HandleTable(8, (k, o) => released.Add((k, o)));

            var partObj = new object();
            var moduleObj = new object();
            var bodyObj = new object();
            var vesselObj = new object();
            var nodeObj = new object();
            var vecObj = new object();

            ulong hPart = table.Allocate(HandleKind.Part, partObj);
            ulong hModule = table.Allocate(HandleKind.PartModule, moduleObj);
            ulong hBody = table.Allocate(HandleKind.Body, bodyObj);
            ulong hVessel = table.Allocate(HandleKind.Vessel, vesselObj);
            ulong hNode = table.Allocate(HandleKind.ManeuverNode, nodeObj);
            ulong hVec = table.Allocate(HandleKind.VecDraw, vecObj);

            int countReleased = table.InvalidateVesselScoped();
            Assert.Equal(4, countReleased);
            Assert.Equal(2, table.Count);

            Assert.False(table.IsValid(hPart));
            Assert.False(table.IsValid(hModule));
            Assert.False(table.IsValid(hVessel));
            Assert.False(table.IsValid(hNode));

            Assert.True(table.TryGet<object>(hBody, HandleKind.Body, out object? bodyOut));
            Assert.Same(bodyObj, bodyOut);
            Assert.True(table.TryGet<object>(hVec, HandleKind.VecDraw, out object? vecOut));
            Assert.Same(vecObj, vecOut);

            Assert.Equal(4, released.Count);
            Assert.DoesNotContain(released, item => item.Kind == HandleKind.Body || item.Kind == HandleKind.VecDraw);
            Assert.Equal(0, table.InvalidateVesselScoped());
        }

        [Fact]
        public void ClearReleasesAllHandlesIncludingVecDrawAndBody()
        {
            var released = new List<(HandleKind Kind, object Target)>();
            var table = new HandleTable(8, (k, o) => released.Add((k, o)));

            ulong hPart = table.Allocate(HandleKind.Part, new object());
            ulong hBody = table.Allocate(HandleKind.Body, new object());
            ulong hVec = table.Allocate(HandleKind.VecDraw, new object());

            int cleared = table.Clear();
            Assert.Equal(3, cleared);
            Assert.Equal(0, table.Count);
            Assert.False(table.IsValid(hPart));
            Assert.False(table.IsValid(hBody));
            Assert.False(table.IsValid(hVec));
            Assert.Equal(3, released.Count);

            Assert.Equal(0, table.Clear());
            Assert.Equal(3, released.Count);
        }

        [Fact]
        public void ReleaseCallbackIsReentrancySafeDuringRelease()
        {
            HandleTable? table = null;
            ulong handle = HandleTable.InvalidHandle;
            ulong reallocated = HandleTable.InvalidHandle;
            bool wasValidDuringCallback = true;
            bool doubleReleaseSucceeded = true;

            table = new HandleTable(2, (_, _) =>
            {
                wasValidDuringCallback = table!.IsValid(handle);
                doubleReleaseSucceeded = table.Release(handle);
                reallocated = table.Allocate(HandleKind.VecDraw, new object());
            });

            handle = table.Allocate(HandleKind.Part, new object());
            Assert.True(table.Release(handle));

            Assert.False(wasValidDuringCallback);
            Assert.False(doubleReleaseSucceeded);
            Assert.NotEqual(HandleTable.InvalidHandle, reallocated);
            Assert.Equal(1, table.Count);
            Assert.True(table.IsValid(reallocated));
        }

        [Fact]
        public void ClearAndInvalidateVesselScopedAreReentrancySafe()
        {
            HandleTable? table = null;
            ulong h1 = HandleTable.InvalidHandle;
            ulong h2 = HandleTable.InvalidHandle;
            ulong hBody = HandleTable.InvalidHandle;
            ulong allocatedDuringClear = HandleTable.InvalidHandle;
            int callbackCount = 0;

            table = new HandleTable(4, (kind, _) =>
            {
                callbackCount++;
                // Both handles must already appear invalid and refuse Release() re-entrantly.
                Assert.False(table!.IsValid(h1));
                Assert.False(table.IsValid(h2));
                Assert.False(table.Release(h1));
                Assert.False(table.Release(h2));

                if (kind == HandleKind.Part && allocatedDuringClear == HandleTable.InvalidHandle)
                {
                    allocatedDuringClear = table.Allocate(HandleKind.VecDraw, new object());
                }
            });

            h1 = table.Allocate(HandleKind.Part, new object());
            h2 = table.Allocate(HandleKind.Vessel, new object());
            hBody = table.Allocate(HandleKind.Body, new object());

            int invalidated = table.InvalidateVesselScoped();
            Assert.Equal(2, invalidated);
            Assert.Equal(2, callbackCount);
            Assert.True(table.IsValid(hBody));
            Assert.True(table.IsValid(allocatedDuringClear));
            Assert.Equal(2, table.Count);

            // Now test Clear() re-entrancy when callback calls Release/IsValid.
            callbackCount = 0;
            table.SetReleaseCallback((_, _) =>
            {
                callbackCount++;
                Assert.False(table.IsValid(hBody));
                Assert.False(table.IsValid(allocatedDuringClear));
                Assert.False(table.Release(hBody));
                Assert.False(table.Release(allocatedDuringClear));
            });

            int cleared = table.Clear();
            Assert.Equal(2, cleared);
            Assert.Equal(2, callbackCount);
            Assert.Equal(0, table.Count);
        }

        [Fact]
        public void SetReleaseCallbackReplacesOrDisablesCallback()
        {
            int firstCount = 0;
            int secondCount = 0;
            var table = new HandleTable(4, (_, _) => firstCount++);

            ulong h1 = table.Allocate(HandleKind.Part, new object());
            Assert.True(table.Release(h1));
            Assert.Equal(1, firstCount);

            table.SetReleaseCallback((_, _) => secondCount++);
            ulong h2 = table.Allocate(HandleKind.Part, new object());
            Assert.True(table.Release(h2));
            Assert.Equal(1, firstCount);
            Assert.Equal(1, secondCount);

            table.SetReleaseCallback(null);
            ulong h3 = table.Allocate(HandleKind.Part, new object());
            Assert.True(table.Release(h3));
            Assert.Equal(1, secondCount);
        }

        [Fact]
        public void SetValidityCallbackRejectsDeadTargetsOnLookupWhileAllowingRelease()
        {
            var released = new List<(HandleKind Kind, object Target)>();
            var deadTargets = new HashSet<object>();
            var table = new HandleTable(8, (kind, target) => released.Add((kind, target)));
            table.SetValidityCallback((_, target) => !deadTargets.Contains(target));

            var aliveObj = new DummyBase();
            var deadObj = new DummyBase();
            var throwingObj = new DummyBase();

            ulong hAlive = table.Allocate(HandleKind.Part, aliveObj);
            ulong hDead = table.Allocate(HandleKind.PartModule, deadObj);
            ulong hThrow = table.Allocate(HandleKind.VecDraw, throwingObj);
            Assert.Equal(3, table.Count);

            deadTargets.Add(deadObj);

            // Dead target fails all lookups.
            Assert.False(table.IsValid(hDead));
            Assert.False(table.TryGet<DummyBase>(hDead, HandleKind.PartModule, out DummyBase? deadOut));
            Assert.Null(deadOut);
            Assert.False(table.TryGetRaw(hDead, out HandleKind deadKind, out object? deadRaw));
            Assert.Equal(HandleKind.None, deadKind);
            Assert.Null(deadRaw);
            Assert.False(table.TryGetKind(hDead, out HandleKind deadKindOnly));
            Assert.Equal(HandleKind.None, deadKindOnly);

            // Alive target still resolves.
            Assert.True(table.IsValid(hAlive));
            Assert.True(table.TryGet<DummyBase>(hAlive, HandleKind.Part, out DummyBase? aliveOut));
            Assert.Same(aliveObj, aliveOut);

            // Validator exception is treated as invalid rather than crashing.
            table.SetValidityCallback((_, target) =>
            {
                if (ReferenceEquals(target, throwingObj))
                {
                    throw new InvalidOperationException("Simulated dead Unity wrapper");
                }

                return !deadTargets.Contains(target);
            });
            Assert.False(table.IsValid(hThrow));
            Assert.False(table.TryGet<DummyBase>(hThrow, HandleKind.VecDraw, out _));

            // Release must still succeed and decrement Count even for dead/throwing targets.
            Assert.True(table.Release(hDead));
            Assert.Equal(2, table.Count);
            Assert.False(table.Release(hDead));

            Assert.True(table.Release(hThrow));
            Assert.Equal(1, table.Count);
            Assert.Equal(2, released.Count);
            Assert.Same(deadObj, released[0].Target);
            Assert.Same(throwingObj, released[1].Target);

            // Clearing validator restores normal behavior.
            table.SetValidityCallback(null);
            Assert.True(table.IsValid(hAlive));
            Assert.True(table.Release(hAlive));
            Assert.Equal(0, table.Count);
        }

        [Fact]
        public void ClearAndInvalidateVesselScopedContinueInvokingCallbacksWhenEarlierCallbackThrows()
        {
            var invoked = new List<(HandleKind Kind, object Target)>();
            var throwOn = new HashSet<object>();
            var table = new HandleTable(8, (kind, target) =>
            {
                invoked.Add((kind, target));
                if (throwOn.Contains(target))
                {
                    throw new InvalidOperationException("Simulated callback failure");
                }
            });

            var p1 = new object();
            var p2 = new object();
            var p3 = new object();
            var v1 = new object();
            var v2 = new object();
            var v3 = new object();

            throwOn.Add(p1);
            throwOn.Add(v1);

            table.Allocate(HandleKind.Part, p1);
            table.Allocate(HandleKind.Vessel, p2);
            table.Allocate(HandleKind.ManeuverNode, p3);
            ulong hVec1 = table.Allocate(HandleKind.VecDraw, v1);
            ulong hVec2 = table.Allocate(HandleKind.VecDraw, v2);
            ulong hVec3 = table.Allocate(HandleKind.Body, v3);

            int invalidated = table.InvalidateVesselScoped();
            Assert.Equal(3, invalidated);
            Assert.Equal(3, table.Count);
            Assert.Equal(3, invoked.Count);
            Assert.Contains(invoked, item => ReferenceEquals(item.Target, p1));
            Assert.Contains(invoked, item => ReferenceEquals(item.Target, p2));
            Assert.Contains(invoked, item => ReferenceEquals(item.Target, p3));

            Assert.True(table.IsValid(hVec1));
            Assert.True(table.IsValid(hVec2));
            Assert.True(table.IsValid(hVec3));

            invoked.Clear();
            int cleared = table.Clear();
            Assert.Equal(3, cleared);
            Assert.Equal(0, table.Count);
            Assert.Equal(3, invoked.Count);
            Assert.Contains(invoked, item => ReferenceEquals(item.Target, v1));
            Assert.Contains(invoked, item => ReferenceEquals(item.Target, v2));
            Assert.Contains(invoked, item => ReferenceEquals(item.Target, v3));
        }
    }
}
