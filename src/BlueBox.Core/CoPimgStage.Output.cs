using System.Security.Cryptography;

namespace BlueBox.Core;

internal sealed partial class CoPimgStage
{
    private sealed partial class Run
    {
        private static string Stem(string raw, string fallback)
        {
            string clean = SafeFiles.TruncateFileName(raw, 120).TrimEnd(' ', '.');
            return clean.Contains('/') || clean.Contains('\\') || !Xp3HxNameResolver.IsSafePath(clean) ? fallback : clean;
        }

        private (string Path, bool Collision) Destination(CoPimgEntry entry, PimgLayer layer, string kind, string? tag = null)
        {
            string dir = Stem(Path.GetFileNameWithoutExtension(entry.Receipt.RelativePath), "container");
            string stem = kind == "layers" ? layer.LayerId.ToString(System.Globalization.CultureInfo.InvariantCulture) :
                Stem(tag ?? layer.Name, $"layer_{layer.LayerId}");
            string ext = kind == "layers" ? layer.Resource!.Format.ToLowerInvariant() : "png";
            for (int i = 0; i < 4096; ++i)
            {
                token.ThrowIfCancellationRequested();
                string suffix = i == 0 ? "" : $"__id{layer.LayerId}_{entry.Receipt.Sha256[..8]}_{i}";
                string name = $"{kind}/{dir}/{stem}{suffix}.{ext}";
                string path = Checked(name);
                if (!stage.reserved.Contains(name) && !File.Exists(path) && !Directory.Exists(path))
                    return (name, i != 0);
            }
            throw new HxExtractionError("output-collision");
        }

        private void Budget(long bytes)
        {
            if ((long)summary.ComposedCount + summary.ExportedLayerCount >= filesLeft ||
                bytes > bytesLeft - summary.BytesWritten) throw new HxExtractionError("budget-exceeded");
            long free = limits.Available?.Invoke() ?? new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;
            if (free < limits.MinFreeBytes || bytes > free - limits.MinFreeBytes)
                throw new HxExtractionError("disk-space-low");
        }

        // Metadata is still writable after cancellation, so the host can report already published files.
        private void AtomicFile(string name, bool repair, Action<FileStream> write, Action<string>? validate = null)
        {
            string part = Checked($"{Guid.NewGuid():N}.part");
            bool created = false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Checked(name))!);
                using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    write(output);
                }
                if (validate != null)
                {
                    validate(SafeFiles.CheckProjectPath(root, part));
                    token.ThrowIfCancellationRequested();
                }
                File.Move(part, Checked(name), overwrite: repair);
                created = false;
            }
            finally { if (created) File.Delete(part); }
        }

        private void Export(Stream input, CoPimgEntry entry, PimgLayer layer)
        {
            const string kind = "layers";
            var key = (entry.Receipt.Identity, kind, layer.Order);
            var resource = layer.Resource!;
            if (resource.Length <= 0 || resource.Offset < 0 || resource.Offset > input.Length - resource.Length)
                throw new HxExtractionError("missing-resource");
            var old = stage.outputs.GetValueOrDefault(key);
            if (old != null && File.Exists(Checked(old.RelativePath)))
            {
                using var saved = File.OpenRead(Checked(old.RelativePath));
                if (saved.Length == resource.Length && SafeFiles.HashStream(saved, token) == old.FileSha256)
                {
                    summary.SkippedLayerCount++;
                    Record("skipped-layer", old);
                    return;
                }
            }
            Budget(resource.Length);
            var (name, collision) = old == null ? Destination(entry, layer, kind) : (old.RelativePath, old.Collision);
            input.Position = resource.Offset;
            string digest = "";
            AtomicFile(name, old != null, output =>
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[Math.Min(resource.Length, 65536)];
                for (int left = resource.Length; left > 0;)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(left, buffer.Length);
                    input.ReadExactly(buffer.AsSpan(0, count));
                    hash.AppendData(buffer, 0, count);
                    output.Write(buffer, 0, count);
                    limits.Writing?.Invoke();
                    left -= count;
                }
                digest = Convert.ToHexString(hash.GetHashAndReset());
            }, part =>
            {
                using var verify = File.OpenRead(part);
                if (verify.Length != resource.Length || SafeFiles.HashStream(verify, token) != digest)
                    throw new HxExtractionError("layer-mismatch");
            });
            summary.ExportedLayerCount++;
            summary.BytesWritten += resource.Length;
            stage.reserved.Add(name);
            stage.outputs[key] = new(kind, entry.Receipt.RelativePath, layer.LayerId, name, resource.Length, digest,
                Collision: collision, Repaired: old != null);
            Record("exported-layer", stage.outputs[key]);
        }

        private sealed record PendingImage(CoPimgEntry Entry, PimgPlan Plan, string Id, CoPimgOutput? Old);

        private void Queue(CoPimgEntry entry, PimgPlan plan, List<PendingImage> pending)
        {
            token.ThrowIfCancellationRequested();
            Report(entry.Receipt);
            if (plan.Error is string reason)
            {
                Failure(reason);
                Record("unresolved", new { entry.Receipt.RelativePath, plan.Target.LayerId, plan.CatalogTag, reason });
                return;
            }
            string id = PlanId(entry, plan);
            var key = (entry.Receipt.Identity, "composed/" + id, plan.Target.Order);
            var old = stage.outputs.GetValueOrDefault(key);
            if (old != null && File.Exists(Checked(old.RelativePath)))
            {
                // Only a live record with a decoded PNG proof is reusable. Hash the exact bytes on
                // the open handle, avoiding a full BGRA decode of every previous page on every call.
                using var saved = File.OpenRead(Checked(old.RelativePath));
                if (old.Proof is { } proof && saved.Length == proof.Bytes && proof.Bytes == old.Bytes &&
                    proof.FileSha256 == old.FileSha256 && SafeFiles.HashStream(saved, token) == old.FileSha256)
                {
                    // Native diff chains do not require a nontransparent full base. A later CSV
                    // stack must pass that stricter validation before it may adopt such a PNG.
                    if (plan.ExplicitStack && !old.ExplicitBaseVerified)
                    {
                        try { PsbPimgComposer.ValidateExplicitBase(entry.Input, entry.Container, plan.Stack[0], token); }
                        catch (InvalidDataException e) when (Reason(e) is string invalid)
                        {
                            Failure(invalid);
                            summary.RemainingPlans--;
                            EstimateRemaining();
                            Record("unresolved", new { entry.Receipt.RelativePath, plan.CatalogTag, reason = invalid });
                            return;
                        }
                    }
                    bool cross = summary.CatalogSha256 != null && old.SelectionSha256 != null &&
                        summary.CatalogSha256 != old.SelectionSha256;
                    if (cross) summary.CrossCatalogReused++;
                    var retained = stage.outputs[key] = old with
                    {
                        CrossCatalogReused = old.CrossCatalogReused || cross,
                        ExplicitBaseVerified = old.ExplicitBaseVerified || plan.ExplicitStack
                    };
                    summary.SkippedExistingCount++;
                    summary.RemainingPlans--;
                    measuredImageBytes += proof.Bytes;
                    EstimateRemaining();
                    Report(entry.Receipt);
                    // Keep the producer on the physical record; journal the current mapping separately.
                    Record("skipped-existing", retained with
                    {
                        CatalogTag = plan.CatalogTag, CatalogSha256 = plan.CatalogTag == null ? null : summary.CatalogSha256,
                        SelectionSha256 = summary.CatalogSha256, CrossCatalogReused = cross
                    });
                    return;
                }
            }
            pending.Add(new(entry, plan, id, old));
        }

        private void ComposeOne(PendingImage image)
        {
            token.ThrowIfCancellationRequested();
            var (entry, plan, id, old) = image;
            const string kind = "composed";
            var layer = plan.Target;
            var container = entry.Container;
            var key = (entry.Receipt.Identity, kind + "/" + id, layer.Order);
            try
            {
                Budget(0);
                var render = PsbPimgComposer.Render(entry.Input, container, plan, token);
                // Stop before reserving an output or creating a part file. Leave the plan pending.
                if (render.Png.Length > bytesLeft - summary.BytesWritten)
                {
                    BlockQuota(render.Png.Length);
                    return;
                }
                Budget(render.Png.Length);
                var (name, collision) = old == null ? Destination(entry, layer, kind, plan.CatalogTag) : (old.RelativePath, old.Collision);
                PimgProof? proof = null;
                AtomicFile(name, old != null, output =>
                {
                    for (int offset = 0; offset < render.Png.Length; offset += 65536)
                    {
                        token.ThrowIfCancellationRequested();
                        output.Write(render.Png, offset, Math.Min(65536, render.Png.Length - offset));
                        limits.Writing?.Invoke();
                    }
                }, part =>
                {
                    proof = PsbPimgComposer.Reopen(part, container.Width, container.Height, token);
                    if (proof.PixelSha256 != render.PixelSha256 || proof.Bytes != render.Png.Length ||
                        proof.FileSha256 != Convert.ToHexString(SHA256.HashData(render.Png)))
                        throw new InvalidDataException("decode-failed");
                });
                summary.ComposedCount++;
                if (old == null) summary.UniqueImages++;
                measuredImageBytes += render.Png.Length;
                summary.BytesWritten += render.Png.Length;
                stage.reserved.Add(name);
                stage.outputs[key] = new(kind, entry.Receipt.RelativePath, layer.LayerId, name, render.Png.Length,
                    proof!.FileSha256, proof, collision, old != null)
                {
                    PlanId = id, ContainerSha256 = entry.Receipt.Sha256,
                    CatalogSha256 = plan.CatalogTag == null ? null : summary.CatalogSha256,
                    SelectionSha256 = summary.CatalogSha256, ExplicitBaseVerified = plan.ExplicitStack,
                    CrossCatalogReused = old?.CrossCatalogReused ?? false,
                    CatalogTag = plan.CatalogTag, StackLayerIds = plan.Stack.Select(l => l.LayerId).ToArray(),
                    StackLayerNames = plan.Stack.Select(l => l.Name).ToArray()
                };
                Record("composed", stage.outputs[key]);
            }
            catch (Exception e) when (Reason(e) is string reason && reason is not
                ("cancelled" or "disk-space-low" or "budget-exceeded" or "io-error" or "unsafe-path" or "input-changed"))
            {
                Failure(reason);
                Record("unresolved", new { entry.Receipt.RelativePath, layer.LayerId, plan.CatalogTag, reason });
            }
        }
    }
}
