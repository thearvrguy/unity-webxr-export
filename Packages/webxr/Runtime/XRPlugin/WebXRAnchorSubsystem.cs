#if HAS_AR_SUBSYSTEMS
using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.XR.ARSubsystems;

namespace WebXR
{
  /// <summary>
  /// ARFoundation XRAnchorSubsystem implementation on top of the WebXR Anchors module
  /// (https://immersive-web.github.io/anchors/).
  /// Requires the "anchors" AR optional feature in WebXRSettings.
  /// Use it through ARAnchorManager, like any other ARFoundation anchor provider.
  /// </summary>
  [Preserve]
  public sealed class WebXRAnchorSubsystem : XRAnchorSubsystem
  {
    internal const string SubsystemId = "WebXR-Anchors";

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void RegisterDescriptor()
    {
      var cinfo = new XRAnchorSubsystemDescriptor.Cinfo
      {
        id = SubsystemId,
        providerType = typeof(WebXRAnchorProvider),
        subsystemTypeOverride = typeof(WebXRAnchorSubsystem),
        supportsTrackableAttachments = false
      };
#if AR_FOUNDATION_6_0_OR_NEWER
      XRAnchorSubsystemDescriptor.Register(cinfo);
#else
      XRAnchorSubsystemDescriptor.Create(cinfo);
#endif
    }

    [Preserve]
    class WebXRAnchorProvider : Provider
    {
      class AnchorEntry
      {
        public int requestId;
        // -1 until the async WebXR createAnchor promise resolves in the page.
        public int jsAnchorId = -1;
        public TrackableId trackableId;
        public Pose pose;
        public TrackingState trackingState = TrackingState.None;
        public bool removeRequested;
      }

      // Salt for building TrackableIds from request ids; any non-zero constant
      // keeps them disjoint from TrackableId.invalidId.
      const ulong TrackableIdSalt = 0x57656258524e4348; // "WebXRNCH"

      int nextRequestId = 1;
      readonly Dictionary<int, AnchorEntry> entriesByRequestId = new Dictionary<int, AnchorEntry>();
      readonly Dictionary<int, AnchorEntry> entriesByJsId = new Dictionary<int, AnchorEntry>();
      readonly Dictionary<TrackableId, AnchorEntry> entriesByTrackableId = new Dictionary<TrackableId, AnchorEntry>();

      readonly List<XRAnchor> pendingAdded = new List<XRAnchor>();
      readonly HashSet<TrackableId> pendingUpdated = new HashSet<TrackableId>();
      readonly List<TrackableId> pendingRemoved = new List<TrackableId>();
      readonly List<XRAnchor> updatedScratch = new List<XRAnchor>();

      public override void Start()
      {
        WebXRSubsystem.OnAnchorCreated += HandleAnchorCreated;
        WebXRSubsystem.OnAnchorDeleted += HandleAnchorDeleted;
        WebXRSubsystem.OnAnchorUpdate += HandleAnchorUpdate;
      }

      public override void Stop()
      {
        WebXRSubsystem.OnAnchorCreated -= HandleAnchorCreated;
        WebXRSubsystem.OnAnchorDeleted -= HandleAnchorDeleted;
        WebXRSubsystem.OnAnchorUpdate -= HandleAnchorUpdate;
        foreach (var entry in entriesByTrackableId.Values)
        {
          if (entry.jsAnchorId >= 0)
          {
            WebXRSubsystem.RemoveAnchor(entry.jsAnchorId);
          }
          else
          {
            entry.removeRequested = true;
          }
        }
        entriesByRequestId.Clear();
        entriesByJsId.Clear();
        entriesByTrackableId.Clear();
        pendingAdded.Clear();
        pendingUpdated.Clear();
        pendingRemoved.Clear();
      }

      public override void Destroy() { }

      public override bool TryAddAnchor(Pose pose, out XRAnchor anchor)
      {
        int requestId = nextRequestId++;
        if (!WebXRSubsystem.TryCreateAnchorFromPose(requestId, pose.position, pose.rotation))
        {
          anchor = default;
          return false;
        }
        var entry = new AnchorEntry
        {
          requestId = requestId,
          trackableId = new TrackableId((ulong)requestId, TrackableIdSalt),
          pose = pose,
          trackingState = TrackingState.None
        };
        entriesByRequestId.Add(requestId, entry);
        entriesByTrackableId.Add(entry.trackableId, entry);
        anchor = ToXRAnchor(entry);
        pendingAdded.Add(anchor);
        return true;
      }

      public override bool TryRemoveAnchor(TrackableId trackableId)
      {
        if (!entriesByTrackableId.TryGetValue(trackableId, out var entry))
        {
          return false;
        }
        if (entry.jsAnchorId >= 0)
        {
          // Removal is reported through HandleAnchorDeleted.
          WebXRSubsystem.RemoveAnchor(entry.jsAnchorId);
        }
        else
        {
          // Still pending in the page; delete it as soon as the promise resolves.
          entry.removeRequested = true;
          RemoveEntry(entry);
        }
        return true;
      }

      public override TrackableChanges<XRAnchor> GetChanges(XRAnchor defaultAnchor, Allocator allocator)
      {
        updatedScratch.Clear();
        foreach (var trackableId in pendingUpdated)
        {
          if (entriesByTrackableId.TryGetValue(trackableId, out var entry))
          {
            updatedScratch.Add(ToXRAnchor(entry));
          }
        }

        var changes = new TrackableChanges<XRAnchor>(pendingAdded.Count, updatedScratch.Count, pendingRemoved.Count, allocator);
        var added = changes.added;
        for (int i = 0; i < pendingAdded.Count; i++)
        {
          added[i] = pendingAdded[i];
        }
        var updated = changes.updated;
        for (int i = 0; i < updatedScratch.Count; i++)
        {
          updated[i] = updatedScratch[i];
        }
        var removed = changes.removed;
        for (int i = 0; i < pendingRemoved.Count; i++)
        {
          removed[i] = pendingRemoved[i];
        }

        pendingAdded.Clear();
        pendingUpdated.Clear();
        pendingRemoved.Clear();
        return changes;
      }

      void HandleAnchorCreated(int requestId, int anchorId)
      {
        if (!entriesByRequestId.TryGetValue(requestId, out var entry))
        {
          // Not one of ours, e.g. requested through the WebXRManager anchor API.
          return;
        }
        if (anchorId < 0)
        {
          // Creation failed in the page; the anchor was already handed to
          // ARFoundation as pending, so report it removed.
          RemoveEntry(entry);
          return;
        }
        if (entry.removeRequested)
        {
          // Removed by the app while creation was still in flight.
          WebXRSubsystem.RemoveAnchor(anchorId);
          entriesByRequestId.Remove(requestId);
          return;
        }
        entry.jsAnchorId = anchorId;
        entriesByJsId.Add(anchorId, entry);
      }

      void HandleAnchorDeleted(int anchorId)
      {
        if (entriesByJsId.TryGetValue(anchorId, out var entry))
        {
          RemoveEntry(entry);
        }
      }

      void HandleAnchorUpdate(WebXRAnchorData anchorData)
      {
        if (!entriesByJsId.TryGetValue(anchorData.id, out var entry))
        {
          return;
        }
        var newState = anchorData.tracked ? TrackingState.Tracking : TrackingState.Limited;
        bool changed = newState != entry.trackingState;
        if (anchorData.tracked)
        {
          var newPose = new Pose(anchorData.position, anchorData.rotation);
          changed |= newPose != entry.pose;
          entry.pose = newPose;
        }
        entry.trackingState = newState;
        if (changed)
        {
          pendingUpdated.Add(entry.trackableId);
        }
      }

      void RemoveEntry(AnchorEntry entry)
      {
        entriesByRequestId.Remove(entry.requestId);
        if (entry.jsAnchorId >= 0)
        {
          entriesByJsId.Remove(entry.jsAnchorId);
        }
        entriesByTrackableId.Remove(entry.trackableId);
        pendingUpdated.Remove(entry.trackableId);
        // The anchor may still be in pendingAdded (added and removed within the
        // same frame); reporting both in one GetChanges is valid, ARFoundation
        // processes additions before removals.
        pendingRemoved.Add(entry.trackableId);
      }

      static XRAnchor ToXRAnchor(AnchorEntry entry)
      {
        return new XRAnchor(entry.trackableId, entry.pose, entry.trackingState, IntPtr.Zero);
      }
    }
  }
}
#endif
