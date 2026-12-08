// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT license.
#if WINDOWS_UWP || DOTNETWINRT_PRESENT
#define SPATIALCOORDINATESYSTEM_API_PRESENT
#endif

using Microsoft.Azure.ObjectAnchors;
using Microsoft.Azure.ObjectAnchors.Unity;
using System;
using System.Threading.Tasks;
using UnityEngine;

public class EnvironmentObservationRenderer : MonoBehaviour
{
    /// <summary>
    /// The query which will provide the environment observations to render.
    /// </summary>
    [HideInInspector]
    public ObjectQuery Query;

    /// <summary>
    /// The topology to use when rendering the environment.
    /// </summary>
    [HideInInspector]
    public EnvironmentObservationTopology EnvironmentTopology;

    /// <summary>
    /// The material to use when the environment is rendered as a point cloud.
    /// </summary>
    public Material PointCloudMaterial;

    private DateTime _lastMeshUpdateTime = DateTime.MinValue;
    private bool _updateInProgress = false;
    private Mesh _mesh;

    private void Start()
    {
        _mesh = GetComponent<MeshFilter>().mesh;
        if (EnvironmentTopology == EnvironmentObservationTopology.PointCloud)
        {
            GetComponent<MeshRenderer>().material = PointCloudMaterial;
        }
    }

    /// <summary>True while an observation update is using the query (it must not be disposed then).</summary>
    public bool UpdateInProgress => _updateInProgress;

    async void Update()
    {
        if (Query != null && !_updateInProgress && (DateTime.Now - _lastMeshUpdateTime) > TimeSpan.FromSeconds(0.5))
        {
            _updateInProgress = true;
            Debug.Log("Updating environment observation renderer mesh");
            try
            {
                EnvironmentObservation observation = await Query.ComputeLatestEnvironmentObservationAsync(EnvironmentTopology);
#if SPATIALCOORDINATESYSTEM_API_PRESENT
                ObjectAnchorsLocation? observationLocation = await _mesh.LocateAndSetFromEnvironmentObservation(observation);
                if (this != null && observationLocation.HasValue)
                {
                    transform.SetPositionAndRotation(observationLocation.Value.Position, observationLocation.Value.Orientation);
                }
#endif
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"Environment observation update failed: {ex.Message}");
            }

            _lastMeshUpdateTime = DateTime.Now;
            _updateInProgress = false;
            Debug.Log("Updated environment observation renderer mesh in time: " + (DateTime.Now - _lastMeshUpdateTime).TotalMilliseconds + "ms");
        }
    }
}
