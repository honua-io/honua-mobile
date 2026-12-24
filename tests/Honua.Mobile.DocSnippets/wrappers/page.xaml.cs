// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Maui.Maps;

namespace SnippetNamespace;

public partial class SamplePage : ContentPage
{
    public SamplePage() => InitializeComponent();

    private void OnMapFeatureTapped(object? sender, HonuaFeatureTappedEventArgs e)
    {
    }

    private void OnMapError(object? sender, HonuaMapErrorEventArgs e)
    {
    }
}
