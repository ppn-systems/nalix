// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;

namespace Nalix.Environment.Configuration.Binding;

/// <summary>
/// The content of one parsed INI file.
/// </summary>
/// <param name="Sections">The key-value pairs of each section, by section name; keys before the first header are under the empty name.</param>
/// <param name="Comments">The comments, by section name or <see cref="IniFormat.CommentKey"/>.</param>
internal sealed record IniDocument(
    Dictionary<string, Dictionary<string, string>> Sections,
    Dictionary<string, string> Comments);
