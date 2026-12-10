using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.XR;

namespace NomaiVR.EffectFixes
{
    internal class ProjectionStoneCameraFix : NomaiVRModule<ProjectionStoneCameraFix.Behaviour, NomaiVRModule.EmptyPatch>
    {
        protected override bool IsPersistent => false;
        protected override OWScene[] Scenes => PlayableScenes;

        public class Behaviour : MonoBehaviour
        {
            private const string CameraRigName = "VrProjectionStoneCameraParent";
            private const string CustomRemoteCameraTypeName = "CustomNomaiRemoteCamera";

            private static Type cachedCustomRemoteCameraType;
            private static FieldInfo customControllingPlatformField;
            private static FieldInfo customOwningPlatformField;
            private static FieldInfo customControllingCameraField;

            private VRProjectionCameraFollower activeFollower;

            internal void Start()
            {
                GlobalMessenger<OWCamera>.AddListener("SwitchActiveCamera", OnSwitchActiveCamera);
                GlobalMessenger.AddListener("ExitNomaiRemoteCamera", OnExitNomaiRemoteCamera);
            }

            internal void OnDestroy()
            {
                GlobalMessenger<OWCamera>.RemoveListener("SwitchActiveCamera", OnSwitchActiveCamera);
                GlobalMessenger.RemoveListener("ExitNomaiRemoteCamera", OnExitNomaiRemoteCamera);
                DeactivateCurrentFollower();
            }

            private void OnExitNomaiRemoteCamera()
            {
                DeactivateCurrentFollower();
            }

            private void OnSwitchActiveCamera(OWCamera activeCamera)
            {
                if (activeCamera == null)
                {
                    DeactivateCurrentFollower();
                    return;
                }

                var vanillaRemoteCamera = activeCamera.GetComponent<NomaiRemoteCamera>();
                if (vanillaRemoteCamera == null)
                {
                    DeactivateCurrentFollower();
                    return;
                }

                if (!TryResolveProjectionContext(
                        activeCamera,
                        vanillaRemoteCamera,
                        out var controllingPlatform,
                        out var owningPlatform,
                        out var controllingCamera))
                {
                    Logs.WriteWarning($"ProjectionStoneCameraFix: could not resolve projection context for {activeCamera.name}");
                    return;
                }

                var rigTransform = GetOrCreateCameraRig(activeCamera.transform);
                var follower = rigTransform.GetComponent<VRProjectionCameraFollower>();
                if (follower == null)
                {
                    follower = rigTransform.gameObject.AddComponent<VRProjectionCameraFollower>();
                }

                if (activeFollower != null && activeFollower != follower)
                {
                    activeFollower.Deactivate();
                }

                activeFollower = follower;
                activeFollower.Activate(
                    activeCamera,
                    controllingCamera,
                    controllingPlatform.transform,
                    owningPlatform,
                    controllingPlatform._playerHologram);
            }

            private void DeactivateCurrentFollower()
            {
                if (activeFollower != null)
                {
                    activeFollower.Deactivate();
                    activeFollower = null;
                }
            }

            private static Transform GetOrCreateCameraRig(Transform cameraTransform)
            {
                if (cameraTransform.parent != null && cameraTransform.parent.name == CameraRigName)
                {
                    return cameraTransform.parent;
                }

                var rigTransform = new GameObject(CameraRigName).transform;
                rigTransform.SetParent(cameraTransform.parent, false);
                rigTransform.localPosition = Vector3.zero;
                rigTransform.localRotation = Quaternion.identity;
                rigTransform.localScale = Vector3.one;

                cameraTransform.SetParent(rigTransform, false);
                cameraTransform.localPosition = Vector3.zero;
                cameraTransform.localRotation = Quaternion.identity;
                cameraTransform.localScale = Vector3.one;

                return rigTransform;
            }

            private static bool TryResolveProjectionContext(
                OWCamera activeCamera,
                NomaiRemoteCamera vanillaRemoteCamera,
                out NomaiRemoteCameraPlatform controllingPlatform,
                out Transform owningPlatform,
                out OWCamera controllingCamera)
            {
                controllingPlatform = vanillaRemoteCamera._controllingPlatform;
                owningPlatform = vanillaRemoteCamera._owningPlatform != null
                    ? vanillaRemoteCamera._owningPlatform.transform
                    : null;
                controllingCamera = vanillaRemoteCamera._controllingCamera;

                if (controllingPlatform == null)
                {
                    var customRemoteCamera = activeCamera.GetComponent(CustomRemoteCameraTypeName);
                    if (customRemoteCamera != null)
                    {
                        CacheCustomRemoteCameraFields(customRemoteCamera.GetType());

                        var customControlling = customControllingPlatformField?.GetValue(customRemoteCamera) as Component;
                        var customOwning = customOwningPlatformField?.GetValue(customRemoteCamera) as Component;
                        var customViewer = customControllingCameraField?.GetValue(customRemoteCamera) as OWCamera;

                        if (customControlling != null)
                        {
                            controllingPlatform = customControlling.GetComponent<NomaiRemoteCameraPlatform>();
                        }

                        if (owningPlatform == null && customOwning != null)
                        {
                            owningPlatform = customOwning.transform;
                        }

                        if (controllingCamera == null)
                        {
                            controllingCamera = customViewer;
                        }
                    }
                }

                if (owningPlatform == null)
                {
                    var parentPlatform = activeCamera.GetComponentInParent<NomaiRemoteCameraPlatform>();
                    if (parentPlatform != null)
                    {
                        owningPlatform = parentPlatform.transform;
                    }
                }

                if (controllingCamera == null)
                {
                    controllingCamera = Locator.GetPlayerCamera();
                }

                return controllingPlatform != null && owningPlatform != null && controllingCamera != null;
            }

            private static void CacheCustomRemoteCameraFields(Type customType)
            {
                if (cachedCustomRemoteCameraType == customType)
                {
                    return;
                }

                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                cachedCustomRemoteCameraType = customType;
                customControllingPlatformField = customType.GetField("_controllingPlatform", flags);
                customOwningPlatformField = customType.GetField("_owningPlatform", flags);
                customControllingCameraField = customType.GetField("_controllingCamera", flags);
            }
        }

        private class VRProjectionCameraFollower : MonoBehaviour
        {
            private OWCamera remoteCamera;
            private OWCamera controllingCamera;
            private Transform controllingPlatform;
            private Transform owningPlatform;
            private Transform localHologramModel;
            private bool isActive;

            private readonly List<Renderer> rendererBuffer = new List<Renderer>(16);
            private readonly List<Renderer> hiddenRenderers = new List<Renderer>(16);

            public void Activate(
                OWCamera remoteCam,
                OWCamera controllingCam,
                Transform controllingPlat,
                Transform owningPlat,
                Transform playerHologram)
            {
                Deactivate();

                remoteCamera = remoteCam;
                controllingCamera = controllingCam;
                controllingPlatform = controllingPlat;
                owningPlatform = owningPlat;
                localHologramModel = playerHologram != null
                    ? playerHologram.Find("Traveller_HEA_Player_v2")
                    : null;

                isActive = true;
                enabled = true;

                remoteCamera.onThisPreCull += OnRemoteCameraPreCull;
                remoteCamera.onThisPostRender += OnRemoteCameraPostRender;
                Application.onBeforeRender += OnBeforeRender;

                SyncRigTransform();
            }

            public void Deactivate()
            {
                if (remoteCamera != null)
                {
                    remoteCamera.onThisPreCull -= OnRemoteCameraPreCull;
                    remoteCamera.onThisPostRender -= OnRemoteCameraPostRender;
                }

                Application.onBeforeRender -= OnBeforeRender;
                RestoreLocalHologramRenderers();

                isActive = false;
                enabled = false;
                remoteCamera = null;
                controllingCamera = null;
                controllingPlatform = null;
                owningPlatform = null;
                localHologramModel = null;
            }

            private void LateUpdate()
            {
                if (!isActive)
                {
                    return;
                }

                if (remoteCamera == null || !remoteCamera.enabled)
                {
                    Deactivate();
                    return;
                }

                SyncDisabledPlayerCameraPose();
                SyncRigTransform();
            }

            private void OnBeforeRender()
            {
                if (!isActive)
                {
                    return;
                }

                SyncRigTransform();
            }

            private void OnRemoteCameraPreCull(OWCamera cam)
            {
                if (!isActive)
                {
                    return;
                }

                SyncRigTransform();
                HideLocalHologramRenderers();
            }

            private void OnRemoteCameraPostRender(OWCamera cam)
            {
                if (cam.mainCamera != null &&
                    cam.mainCamera.stereoEnabled &&
                    cam.mainCamera.stereoActiveEye == Camera.MonoOrStereoscopicEye.Left)
                {
                    return;
                }

                RestoreLocalHologramRenderers();
            }

            private void OnDisable()
            {
                RestoreLocalHologramRenderers();
            }

            private void OnDestroy()
            {
                Deactivate();
            }

            private void SyncDisabledPlayerCameraPose()
            {
                if (controllingCamera == null || controllingCamera.enabled)
                {
                    return;
                }

                controllingCamera.transform.localPosition = InputTracking.GetLocalPosition(XRNode.CenterEye);
                controllingCamera.transform.localRotation = InputTracking.GetLocalRotation(XRNode.CenterEye);
            }

            private void SyncRigTransform()
            {
                if (controllingPlatform == null || owningPlatform == null || controllingCamera == null)
                {
                    return;
                }

                var playerCameraParent = controllingCamera.transform.parent;
                if (playerCameraParent == null)
                {
                    return;
                }

                var localPos = controllingPlatform.InverseTransformPoint(playerCameraParent.position);
                var localRot = Quaternion.Inverse(controllingPlatform.rotation) * playerCameraParent.rotation;

                transform.position = owningPlatform.TransformPoint(localPos);
                transform.rotation = owningPlatform.rotation * localRot;
            }

            private void HideLocalHologramRenderers()
            {
                RestoreLocalHologramRenderers();
                if (localHologramModel == null)
                {
                    return;
                }

                localHologramModel.GetComponentsInChildren(false, rendererBuffer);
                for (var i = 0; i < rendererBuffer.Count; i++)
                {
                    var renderer = rendererBuffer[i];
                    if (renderer != null && renderer.enabled)
                    {
                        renderer.enabled = false;
                        hiddenRenderers.Add(renderer);
                    }
                }
                rendererBuffer.Clear();
            }

            private void RestoreLocalHologramRenderers()
            {
                for (var i = 0; i < hiddenRenderers.Count; i++)
                {
                    var renderer = hiddenRenderers[i];
                    if (renderer != null)
                    {
                        renderer.enabled = true;
                    }
                }
                hiddenRenderers.Clear();
            }
        }
    }
}

