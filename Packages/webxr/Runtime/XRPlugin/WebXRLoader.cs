using System.Collections.Generic;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.Management;
#if HAS_AR_SUBSYSTEMS
using UnityEngine.XR.ARSubsystems;
#endif

namespace WebXR
{
  public class WebXRLoader : XRLoaderHelper
  {
    static readonly List<WebXRSubsystemDescriptor> sampleSubsystemDescriptors = new List<WebXRSubsystemDescriptor>();
    static readonly List<XRDisplaySubsystemDescriptor> displaySubsystemDescriptors = new List<XRDisplaySubsystemDescriptor>();
    static readonly List<XRInputSubsystemDescriptor> inputSubsystemDescriptors = new List<XRInputSubsystemDescriptor>();
#if HAS_AR_SUBSYSTEMS
    static readonly List<XRAnchorSubsystemDescriptor> anchorSubsystemDescriptors = new List<XRAnchorSubsystemDescriptor>();
    static readonly List<XRPlaneSubsystemDescriptor> planeSubsystemDescriptors = new List<XRPlaneSubsystemDescriptor>();
#endif
    public WebXRSubsystem WebXRSubsystem => GetLoadedSubsystem<WebXRSubsystem>();
    public XRDisplaySubsystem XRDisplaySubsystem => GetLoadedSubsystem<XRDisplaySubsystem>();
    public XRInputSubsystem XRInputSubsystem => GetLoadedSubsystem<XRInputSubsystem>();
#if HAS_AR_SUBSYSTEMS
    public XRAnchorSubsystem XRAnchorSubsystem => GetLoadedSubsystem<XRAnchorSubsystem>();
    public XRPlaneSubsystem XRPlaneSubsystem => GetLoadedSubsystem<XRPlaneSubsystem>();
#endif
    private bool useXRDisplaySubsystem = true;

#if UNITY_WEBGL && !UNITY_EDITOR
    [DllImport("__Internal")]
    public static extern void SetWebXRSettings(string settingsJson);

    [DllImport("__Internal")]
    private static extern void RegisterWebXRPlugin();
#endif

    public override bool Initialize()
    {
#if UNITY_WEBGL && !UNITY_EDITOR
      RegisterWebXRPlugin();
#endif
      WebXRSettings settings = WebXRSettings.GetSettings();
      if (settings != null)
      {
        Debug.Log($"Got WebXRSettings");
#if UNITY_WEBGL && !UNITY_EDITOR
        SetWebXRSettings(settings.ToJson());
#endif
        Debug.Log($"Sent WebXRSettings");
        useXRDisplaySubsystem = !settings.DisableXRDisplaySubsystem;
      }
      XRSettings.useOcclusionMesh = false;
      CreateSubsystem<WebXRSubsystemDescriptor, WebXRSubsystem>(sampleSubsystemDescriptors, typeof(WebXRSubsystem).FullName);
#if HAS_AR_SUBSYSTEMS
      // Started/stopped by ARFoundation trackable managers (e.g. ARAnchorManager, ARPlaneManager).
      CreateSubsystem<XRAnchorSubsystemDescriptor, XRAnchorSubsystem>(anchorSubsystemDescriptors, WebXRAnchorSubsystem.SubsystemId);
      CreateSubsystem<XRPlaneSubsystemDescriptor, XRPlaneSubsystem>(planeSubsystemDescriptors, WebXRPlaneSubsystem.SubsystemId);
#endif
      return WebXRSubsystem != null;
    }

    public void StartEssentialSubsystems()
    {
      if (useXRDisplaySubsystem)
      {
        CreateSubsystem<XRDisplaySubsystemDescriptor, XRDisplaySubsystem>(displaySubsystemDescriptors, "WebXR Display");
        XRDisplaySubsystem.Start();
      }
      CreateSubsystem<XRInputSubsystemDescriptor, XRInputSubsystem>(inputSubsystemDescriptors, "WebXR Tracked Display");
      XRInputSubsystem.Start();
      // TODO: Enable Single-Pass rendering
      // Debug.LogError(XRDisplaySubsystem.supportedTextureLayouts);
    }

    public void EndEssentialSubsystems()
    {
      if (useXRDisplaySubsystem)
      {
        XRDisplaySubsystem.Stop();
        XRDisplaySubsystem.Destroy();
      }
      XRInputSubsystem.Stop();
      XRInputSubsystem.Destroy();
    }

    public override bool Start()
    {
      WebXRSubsystem.Start();
      WebXRSubsystem.webXRLoader = this;
      return true;
    }

    public override bool Stop()
    {
      WebXRSubsystem.Stop();
      return base.Stop();
    }

    public override bool Deinitialize()
    {
#if HAS_AR_SUBSYSTEMS
      XRAnchorSubsystem?.Destroy();
      XRPlaneSubsystem?.Destroy();
#endif
      WebXRSubsystem.Destroy();
      if (useXRDisplaySubsystem)
      {
        XRDisplaySubsystem?.Destroy();
      }
      XRInputSubsystem?.Destroy();
      return base.Deinitialize();
    }
  }
}