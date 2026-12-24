// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;

namespace Nalix.Environment.Configuration.Binding;

/// <summary>
/// The content of one section when a configuration container started to bind from it.
/// </summary>
/// <param name="Section">The section of the container.</param>
/// <param name="Values">The keys and values the section held.</param>
/// <param name="TemplateStamp">
/// The number of template writes made before. A later one added its key to the section after this snapshot.
/// </param>
internal sealed record SectionSnapshot(string Section, Dictionary<string, string> Values, long TemplateStamp);
