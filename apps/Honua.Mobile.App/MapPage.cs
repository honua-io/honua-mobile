// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

#if WINDOWS || (IOS && HONUA_MAP_SMOKE)
using Honua.Mobile.Maui.Controls;
using Honua.Mobile.Maui.Maps;

namespace Honua.Mobile.App;

internal sealed class MapPage : ContentPage
{
    // A small in-memory field survey that can be explored before connecting a server.
    private const string SurveyStyle = """
        {
          "version": 8,
          "sources": {
            "survey": { "type": "geojson", "data": { "type": "FeatureCollection", "features": [
              { "type": "Feature", "properties": { "name": "Sample survey area" }, "geometry": {
                "type": "Polygon", "coordinates": [[[-157.86,21.313],[-157.854,21.306],[-157.846,21.309],[-157.852,21.317],[-157.86,21.313]]] } },
              { "type": "Feature", "properties": { "name": "Sample inspection site" }, "geometry": {
                "type": "Point", "coordinates": [-157.853,21.312] } }
            ] } }
          },
          "layers": [
            { "id": "background", "type": "background", "paint": { "background-color": "#e6eeec" } },
            { "id": "survey-area", "type": "fill", "source": "survey", "filter": ["==", "$type", "Polygon"],
              "paint": { "fill-color": "#9bd1ba", "fill-outline-color": "#31765d" } },
            { "id": "sites", "type": "circle", "source": "survey", "filter": ["==", "$type", "Point"],
              "paint": { "circle-radius": 9, "circle-color": "#215b4a", "circle-stroke-width": 2, "circle-stroke-color": "#fff" } }
          ]
        }
        """;

    internal HonuaMapView Map { get; } = new()
    {
        Center = new(21.312, -157.853),
        Zoom = 14,
        StyleSource = HonuaMapStyleSource.FromJson(SurveyStyle),
    };

    public MapPage()
    {
        Title = "Map";
        var status = new Label { Text = "Honolulu sample survey", Margin = 12 };
        Map.FeatureTapped += (_, args) =>
        {
            var feature = args.Features.FirstOrDefault();
            if (feature?.Properties.TryGetValue("name", out var name) == true)
            {
                status.Text = name.GetString();
            }
        };
        Map.MapError += (_, args) => status.Text = args.Message;
        var grid = new Grid { RowDefinitions = { new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto) } };
        grid.Add(Map);
        grid.Add(status, 0, 1);
        Content = grid;
    }
}
#endif
