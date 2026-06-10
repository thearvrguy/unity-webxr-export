#if HAS_AR_SUBSYSTEMS
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.XR.ARSubsystems;

namespace WebXR
{
  /// <summary>
  /// ARFoundation XRPlaneSubsystem implementation on top of the WebXR Plane Detection module
  /// (https://immersive-web.github.io/real-world-geometry/plane-detection.html),
  /// enabled by default in Chrome for Android since version 147.
  /// Requires the "plane_detection" AR optional feature in WebXRSettings.
  /// Use it through ARPlaneManager, like any other ARFoundation plane provider.
  /// </summary>
  [Preserve]
  public sealed class WebXRPlaneSubsystem : XRPlaneSubsystem
  {
    internal const string SubsystemId = "WebXR-Planes";

    internal const int MaxPlanes = 16;
    internal const int MaxPolygonVertices = 32;
    // frame, id, tracked, orientation, lastChangedTime, polygonCount,
    // position (3), rotation (4), polygon vertices (2 each).
    internal const int PlaneStride = 6 + 7 + 2 * MaxPolygonVertices;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void RegisterDescriptor()
    {
      var cinfo = new XRPlaneSubsystemDescriptor.Cinfo
      {
        id = SubsystemId,
        providerType = typeof(WebXRPlaneProvider),
        subsystemTypeOverride = typeof(WebXRPlaneSubsystem),
        supportsHorizontalPlaneDetection = true,
        supportsVerticalPlaneDetection = true,
        supportsArbitraryPlaneDetection = false,
        supportsBoundaryVertices = true,
        supportsClassification = false
      };
#if AR_FOUNDATION_6_0_OR_NEWER
      XRPlaneSubsystemDescriptor.Register(cinfo);
#else
      XRPlaneSubsystemDescriptor.Create(cinfo);
#endif
    }

    [Preserve]
    class WebXRPlaneProvider : Provider
    {
      class PlaneEntry
      {
        public BoundedPlane plane;
        public Vector2[] boundary;
        public float lastChangedTime;
      }

      // Salt for building TrackableIds from the JS-side plane ids; any non-zero
      // constant keeps them disjoint from TrackableId.invalidId.
      const ulong TrackableIdSalt = 0x576562585052504c; // "WebXRPLN"

      static readonly float[] planesArray = new float[MaxPlanes * PlaneStride];

      readonly Dictionary<TrackableId, PlaneEntry> planes = new Dictionary<TrackableId, PlaneEntry>();
      readonly Dictionary<TrackableId, PlaneEntry> currentScratch = new Dictionary<TrackableId, PlaneEntry>();
      readonly List<BoundedPlane> addedScratch = new List<BoundedPlane>();
      readonly List<BoundedPlane> updatedScratch = new List<BoundedPlane>();
      readonly List<TrackableId> removedScratch = new List<TrackableId>();

      PlaneDetectionMode requestedMode = PlaneDetectionMode.Horizontal | PlaneDetectionMode.Vertical;

      public override PlaneDetectionMode requestedPlaneDetectionMode
      {
        get => requestedMode;
        set => requestedMode = value;
      }

      // The WebXR session reports every plane the browser detects; filtering
      // per requested mode happens when parsing the shared array.
      public override PlaneDetectionMode currentPlaneDetectionMode =>
          PlaneDetectionMode.Horizontal | PlaneDetectionMode.Vertical;

      public override void Start()
      {
#if UNITY_WEBGL && !UNITY_EDITOR
        Native.InitPlanesArray(planesArray);
#endif
      }

      public override void Stop()
      {
        planes.Clear();
      }

      public override void Destroy() { }

      public override TrackableChanges<BoundedPlane> GetChanges(BoundedPlane defaultPlane, Allocator allocator)
      {
        currentScratch.Clear();
        addedScratch.Clear();
        updatedScratch.Clear();
        removedScratch.Clear();

        for (int slot = 0; slot < MaxPlanes; slot++)
        {
          ParseSlot(slot);
        }

        foreach (var trackableId in planes.Keys)
        {
          if (!currentScratch.ContainsKey(trackableId))
          {
            removedScratch.Add(trackableId);
          }
        }

        planes.Clear();
        foreach (var kvp in currentScratch)
        {
          planes.Add(kvp.Key, kvp.Value);
        }

        var changes = new TrackableChanges<BoundedPlane>(addedScratch.Count, updatedScratch.Count, removedScratch.Count, allocator);
        var added = changes.added;
        for (int i = 0; i < addedScratch.Count; i++)
        {
          added[i] = addedScratch[i];
        }
        var updated = changes.updated;
        for (int i = 0; i < updatedScratch.Count; i++)
        {
          updated[i] = updatedScratch[i];
        }
        var removed = changes.removed;
        for (int i = 0; i < removedScratch.Count; i++)
        {
          removed[i] = removedScratch[i];
        }
        return changes;
      }

      public override void GetBoundary(TrackableId trackableId, Allocator allocator, ref NativeArray<Vector2> boundary)
      {
        if (planes.TryGetValue(trackableId, out var entry) && entry.boundary != null)
        {
          CreateOrResizeNativeArrayIfNecessary(entry.boundary.Length, allocator, ref boundary);
          for (int i = 0; i < entry.boundary.Length; i++)
          {
            boundary[i] = entry.boundary[i];
          }
        }
        else
        {
          CreateOrResizeNativeArrayIfNecessary(0, allocator, ref boundary);
        }
      }

      void ParseSlot(int slot)
      {
        int basePosition = slot * PlaneStride;
        int planeId = (int)planesArray[basePosition + 1];
        if (planeId < 0)
        {
          return;
        }

        var trackableId = new TrackableId((ulong)planeId, TrackableIdSalt);
        bool tracked = planesArray[basePosition + 2] != 0;
        planes.TryGetValue(trackableId, out var previous);

        if (!tracked)
        {
          // Pose lost this frame; keep the last known data with Limited tracking.
          if (previous == null)
          {
            return;
          }
          var limitedPlane = WithTrackingState(previous.plane, TrackingState.Limited);
          if (previous.plane.trackingState != TrackingState.Limited)
          {
            updatedScratch.Add(limitedPlane);
          }
          currentScratch.Add(trackableId, new PlaneEntry
          {
            plane = limitedPlane,
            boundary = previous.boundary,
            lastChangedTime = previous.lastChangedTime
          });
          return;
        }

        int orientation = (int)planesArray[basePosition + 3];
        float lastChangedTime = planesArray[basePosition + 4];
        int polygonCount = Mathf.Clamp((int)planesArray[basePosition + 5], 0, MaxPolygonVertices);

        var pose = new Pose(
            new Vector3(planesArray[basePosition + 6], planesArray[basePosition + 7], planesArray[basePosition + 8]),
            new Quaternion(planesArray[basePosition + 9], planesArray[basePosition + 10], planesArray[basePosition + 11], planesArray[basePosition + 12]));

        var alignment = GetAlignment(orientation, pose);
        if (!MatchesRequestedMode(alignment))
        {
          return;
        }

        bool boundaryChanged = previous == null || !Mathf.Approximately(previous.lastChangedTime, lastChangedTime);
        Vector2[] boundary;
        Vector2 center;
        Vector2 size;
        if (boundaryChanged || previous.boundary == null)
        {
          boundary = new Vector2[polygonCount];
          var min = new Vector2(float.MaxValue, float.MaxValue);
          var max = new Vector2(float.MinValue, float.MinValue);
          var centroid = Vector2.zero;
          for (int i = 0; i < polygonCount; i++)
          {
            var point = new Vector2(
                planesArray[basePosition + 13 + i * 2],
                planesArray[basePosition + 13 + i * 2 + 1]);
            boundary[i] = point;
            min = Vector2.Min(min, point);
            max = Vector2.Max(max, point);
            centroid += point;
          }
          if (polygonCount > 0)
          {
            centroid /= polygonCount;
            center = centroid;
            size = max - min;
          }
          else
          {
            center = Vector2.zero;
            size = Vector2.zero;
          }
        }
        else
        {
          boundary = previous.boundary;
          center = previous.plane.centerInPlaneSpace;
          size = previous.plane.size;
        }

        var plane = MakeBoundedPlane(trackableId, pose, center, size, alignment, TrackingState.Tracking);

        if (previous == null)
        {
          addedScratch.Add(plane);
        }
        else if (boundaryChanged
            || previous.plane.trackingState != TrackingState.Tracking
            || previous.plane.pose != pose)
        {
          updatedScratch.Add(plane);
        }

        currentScratch.Add(trackableId, new PlaneEntry
        {
          plane = plane,
          boundary = boundary,
          lastChangedTime = lastChangedTime
        });
      }

      bool MatchesRequestedMode(PlaneAlignment alignment)
      {
        switch (alignment)
        {
          case PlaneAlignment.HorizontalUp:
          case PlaneAlignment.HorizontalDown:
            return (requestedMode & PlaneDetectionMode.Horizontal) != 0;
          case PlaneAlignment.Vertical:
            return (requestedMode & PlaneDetectionMode.Vertical) != 0;
          default:
            return true;
        }
      }

      static PlaneAlignment GetAlignment(int orientation, Pose pose)
      {
        switch (orientation)
        {
          case 1:
            return (pose.rotation * Vector3.up).y >= 0 ? PlaneAlignment.HorizontalUp : PlaneAlignment.HorizontalDown;
          case 2:
            return PlaneAlignment.Vertical;
          default:
            return PlaneAlignment.NotAxisAligned;
        }
      }

      static BoundedPlane WithTrackingState(BoundedPlane plane, TrackingState trackingState)
      {
        return MakeBoundedPlane(plane.trackableId, plane.pose, plane.centerInPlaneSpace, plane.size, plane.alignment, trackingState);
      }

      static BoundedPlane MakeBoundedPlane(TrackableId trackableId, Pose pose, Vector2 center, Vector2 size, PlaneAlignment alignment, TrackingState trackingState)
      {
#if AR_FOUNDATION_6_0_OR_NEWER
        return new BoundedPlane(trackableId, TrackableId.invalidId, pose, center, size, alignment, trackingState, IntPtr.Zero, PlaneClassifications.None);
#else
        return new BoundedPlane(trackableId, TrackableId.invalidId, pose, center, size, alignment, trackingState, IntPtr.Zero, PlaneClassification.None);
#endif
      }

#if UNITY_WEBGL && !UNITY_EDITOR
      static class Native
      {
        [DllImport("__Internal")]
        public static extern void InitPlanesArray(float[] array);
      }
#endif
    }
  }
}
#endif
