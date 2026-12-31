using System.Reflection;
using IOScene;
using PlaIO.Model;

namespace PlaIO.Scene;

/// <summary>
/// Turns an Archicad container (a .pla or .pln file) into a scene (<see cref="SceneDocument"/>) with its decoded
/// elements, levels, grids, properties and supported meshes.
/// </summary>
/// <remarks>
/// <para>The persisted identity is the model key together with the saved Archicad element GUID in D format.
/// The model uses the supplied <see cref="PlaSceneOptions.ModelKey"/> or the file name with its extension.</para>
/// </remarks>
public static class PlaSceneReader
{
    private const int ModelId = 1;

    /// <summary>Reads the container at <paramref name="path"/> and converts the decoded model to a scene.</summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty, or <see cref="PlaSceneOptions.ModelKey"/> is empty.</exception>
    public static PlaSceneResult Read(string path, PlaSceneOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string key = options?.ModelKey ?? Path.GetFileName(path);
        if (key.Length == 0) throw new ArgumentException("The model key is empty.", nameof(options));
        return Map(path, key);
    }

    private static PlaSceneResult Map(string path, string key)
    {
        using var document = PlaDocument.Open(path);
        var scene = new SceneDocument { Title = key };
        scene.Models.Add(new SceneModel
        {
            Id = ModelId,
            Key = key,
            Name = key,
            SourceFormat = SourceFormat(path),
            Producer = Producer,
        });
        bool hasClassTable = document.HasObjectClassTable;
        var diagnostics = new List<SceneDiagnostic>();
        var levels = new Dictionary<int, int>();
        foreach (var story in hasClassTable ? document.ReadStories() : [])
        {
            int id = scene.Levels.Count + 1;
            levels.Add(story.Index, id);
            scene.Levels.Add(new SceneLevel { Id = id, ModelId = ModelId, Name = story.Name, Elevation = story.ElevationToProjectZero });
        }

        if (hasClassTable) AddGrids(scene, document.ReadGridAxes(), diagnostics);
        var elements = hasClassTable ? document.ReadElements() : [];
        if (elements.Count == 0)
        {
            if (scene.Grids.Count == 0 && diagnostics.Count == 0)
                diagnostics.Add(new(SceneSeverity.Info, "container-only", "The model contains no decoded elements."));
            return new PlaSceneResult { Document = scene, Diagnostics = diagnostics.AsReadOnly() };
        }

        var classifications = elements.Any(element => element.Classifications is { Count: > 0 })
            ? document.ReadClassificationSystems() : [];
        var assigned = new HashSet<PlaClassificationAssignment>(
            elements.SelectMany(element => element.Classifications ?? Array.Empty<PlaClassificationAssignment>()));
        var materials = new PlaMaterialCatalog([], []);
        if (elements.Any(element => element.BuildingMaterialIndex.HasValue || element.CompositeIndex.HasValue))
        {
            try
            {
                materials = document.ReadMaterialCatalog(out var rejected);
                if (rejected.Count != 0)
                {
                    // Composite indices are local to their catalog, but GUIDs span both attribute classes.
                    var indices = rejected.Select(record => record.Index).ToHashSet();
                    var guids = rejected.Select(record => record.Guid).ToHashSet();
                    indices.UnionWith(materials.Composites.Where(c => guids.Contains(c.Guid)).Select(c => c.Index));
                    var materialIndices = materials.BuildingMaterials.Where(m => guids.Contains(m.Guid))
                        .Select(m => m.Index).ToHashSet();
                    if (elements.Any(e => (e.CompositeIndex is int c && indices.Contains(c)) ||
                        (e.BuildingMaterialIndex is int m && materialIndices.Contains(m))))
                    {
                        materials = materials with
                        {
                            Composites = materials.Composites.Where(c => !indices.Contains(c.Index)).ToArray(),
                            BuildingMaterials = materials.BuildingMaterials.Where(m => !materialIndices.Contains(m.Index)).ToArray(),
                        };
                        diagnostics.Add(new(SceneSeverity.Warning, "material-catalog-unavailable",
                            "A referenced attribute shares an index or GUID with an unreadable composite; raw indices and geometry are retained."));
                    }
                }
            }
            catch (InvalidDataException)
            {
                // This catalog enriches the existing references, not the geometry. Preserve the
                // decoded indices and meshes when a conflicting or unreadable catalog cannot be resolved.
                diagnostics.Add(new(SceneSeverity.Warning, "material-catalog-unavailable",
                    "Building material and composite labels are unavailable because the saved catalog could not be read."));
            }
        }
        var properties = new PlaSceneProperties(document.ReadPropertyCatalog(), classifications, assigned, materials);
        var byGuid = new Dictionary<Guid, SceneElement>(elements.Count);
        foreach (var element in elements)
        {
            var mapped = new SceneElement
            {
                Id = scene.Elements.Count + 1,
                ModelId = ModelId,
                SourceId = element.Guid.ToString("D"),
                Name = string.IsNullOrEmpty(element.ElementId) ? element.Type : element.ElementId,
                Category = element.Type,
                LevelId = element.HomeStoryIndex is { } index && levels.TryGetValue(index, out int level) ? level : null,
            };
            scene.Elements.Add(mapped);
            byGuid.Add(element.Guid, mapped);
            properties.Map(scene, element, mapped);
            if (element.SlabGeometry is { VerticalPrisms: { } prisms } slab)
                PlaExtrusionMesh.Add(scene, mapped.Id, prisms, slab.Bottom, slab.Top);
            if (element.WallExtrusion is { } wall)
                PlaExtrusionMesh.Add(scene, mapped.Id, wall);
            if (element.ColumnExtrusion is { } column)
                PlaExtrusionMesh.Add(scene, mapped.Id, column);
            if (element.ColumnCutMesh is { } cut)
            {
                int geometryId = scene.Geometries.Count + 1;
                scene.Geometries.Add(new SceneGeometry
                {
                    Id = geometryId,
                    Vertices = cut.Vertices.Select(p => new Vector3d(p.X, p.Y, p.Z)).ToArray(),
                    Indices = cut.Indices,
                });
                scene.Instances.Add(new SceneInstance
                {
                    ElementId = mapped.Id,
                    GeometryId = geometryId,
                    Transform = Transform3d.Identity with { Translation = new Vector3d(cut.Origin.X, cut.Origin.Y, cut.Origin.Z) },
                });
            }
        }

        foreach (var element in elements)
        {
            if (element.Type == "Door" && element.HostGuid is { } host &&
                byGuid.TryGetValue(host, out var parent) && parent.Category == "Wall")
                byGuid[element.Guid].ParentId = parent.Id;
        }

        int withoutMesh = elements.Count - scene.Instances.Select(i => i.ElementId).Distinct().Count();
        if (withoutMesh > 0)
            diagnostics.Add(new(SceneSeverity.Info, "geometry-incomplete", FormattableString.Invariant(
                $"Triangle meshes are unavailable for {withoutMesh} of {elements.Count} decoded elements.")));
        return new PlaSceneResult { Document = scene, Diagnostics = diagnostics.AsReadOnly() };
    }

    private static void AddGrids(SceneDocument scene, IReadOnlyList<PlaGridAxis> axes, List<SceneDiagnostic> diagnostics)
    {
        const double gridChordErrorMetres = 0.001;
        var grid = new SceneGridSystem { ModelId = ModelId };
        int missingElevation = 0, untessellated = 0;
        foreach (var axis in axes)
        {
            if (axis.ElevationToProjectZero is not { } elevation)
            {
                missingElevation++;
                continue;
            }

            if (axis.Arc is null)
            {
                grid.Lines.Add(new SceneGridLine
                {
                    Name = axis.Label,
                    Start = new Vector3d(axis.Start.X, axis.Start.Y, elevation),
                    End = new Vector3d(axis.End.X, axis.End.Y, elevation),
                    Elevation = elevation,
                });
            }
            else if (axis.Tessellate(gridChordErrorMetres) is { } samples)
            {
                (grid.Paths ??= []).Add(new SceneGridPath
                {
                    Name = axis.Label,
                    Points = samples.Select(point => new Vector3d(point.X, point.Y, elevation)).ToList(),
                });
            }
            else untessellated++;
        }

        if (grid.Lines.Count > 0 || grid.Paths is { Count: > 0 }) scene.Grids.Add(grid);
        if (missingElevation > 0)
            diagnostics.Add(new(SceneSeverity.Info, "grid-elevation-unavailable", FormattableString.Invariant(
                $"Project elevations are unavailable for {missingElevation} of {axes.Count} decoded grid axes.")));
        if (untessellated > 0)
            diagnostics.Add(new(SceneSeverity.Info, "grid-tessellation-unavailable", FormattableString.Invariant(
                $"A path could not be sampled for {untessellated} of {axes.Count} decoded grid axes.")));
    }

    private static string? SourceFormat(string path)
    {
        string extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return extension is "pla" or "pln" ? extension : null;
    }

    /// <summary>"PlaIO.Scene" and the version of this assembly without the source revision.</summary>
    private static string Producer { get; } = "PlaIO.Scene " + (typeof(PlaSceneReader).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(PlaSceneReader).Assembly.GetName().Version?.ToString(3));
}
