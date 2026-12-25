using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2ModCli.Regression;

internal static class RegressionBlender
{
	private static string ResolveBlender()
	{
		var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		var executable = Environment.GetEnvironmentVariable("HD2_BLENDER");
		if (string.IsNullOrWhiteSpace(executable) && !string.IsNullOrWhiteSpace(local))
		{
			var cache = Path.Combine(local, "HD2ModManager", "blender.path");
			if (File.Exists(cache)) executable = File.ReadAllText(cache).Trim();
		}
		if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable))
			throw new FileNotFoundException($"找不到 Blender 5.3（{executable}）。请用 HD2_BLENDER 指定可执行文件的绝对路径。", executable);
		return executable;
	}
	private static readonly string[] Deliverables = ["poses.blend", "stand-front.png", "rifle-side.png", "rifle-left-hand.png", "rifle-right-hand.png"];

	public static async Task<string[]> RunAsync(RegressionPatch patch, RegressionMotion motion, string id, string scratch,
		string output, string? texconv, string? cutout, CancellationToken token, bool frameBody = false)
	{
		var executable = ResolveBlender();
		if (texconv is null) throw new FileNotFoundException("Blender 回放需要 texconv 解码最终补丁的贴图。");
		var work = Directory.CreateDirectory(Path.Combine(scratch, "blender")).FullName;
		var script = Path.Combine(work, "blender_pose_review.py");
		using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("HD2ModCli.Regression.blender_pose_review.py") ??
			throw new InvalidOperationException("缺少 Blender 回放脚本。"))
		using (var file = File.Create(script))
			await resource.CopyToAsync(file, token).ConfigureAwait(false);

		var surfaces = patch.Surfaces.Where(surface => patch.PreviewUnits.Count == 0 || patch.PreviewUnits.Contains(surface.Unit)).ToArray();
		if (surfaces.Length == 0) throw new InvalidDataException("低污染预览布局没有可见表面。");
		var rigs = surfaces.Select(surface => surface.Rig).Distinct().ToArray();
		var rigIndexes = rigs.Select((rig, index) => (rig, index)).ToDictionary(row => row.rig, row => row.index);
		using (var geometry = new BinaryWriter(File.Create(Path.Combine(work, "geometry.bin"))))
		{
			geometry.Write(surfaces.Length);
			foreach (var surface in surfaces)
			{
				token.ThrowIfCancellationRequested();
				geometry.Write(rigIndexes[surface.Rig]);
				geometry.Write(surface.Material);
				geometry.Write(surface.Vertices.Length);
				geometry.Write(surface.Faces.Length);
				for (var i = 0; i < surface.Vertices.Length; i++)
				{
					var vertex = surface.Vertices[i];
					geometry.Write((float)vertex.Position.X);
					geometry.Write((float)vertex.Position.Y);
					geometry.Write((float)vertex.Position.Z);
					geometry.Write(surface.Uvs[i].U);
					geometry.Write(surface.Uvs[i].V);
					var weights = vertex.Influences.Where(influence => influence.Slot >= 0 && influence.Weight > 0).ToArray();
					geometry.Write(weights.Length);
					foreach (var weight in weights)
					{
						geometry.Write(weight.Slot);
						geometry.Write(weight.Weight);
					}
				}
				foreach (var (a, b, c) in surface.Faces)
				{
					geometry.Write(a);
					geometry.Write(b);
					geometry.Write(c);
				}
			}
		}

		var descriptions = new List<object>();
		var payloadReader = new PatchEntryPayloadReader();
		var encoder = new Bc7Encoder(texconv);
		var textures = new Dictionary<ulong, string?>();
		foreach (var idMaterial in surfaces.Select(surface => surface.Material).Distinct())
		{
			if (!patch.Entries.TryGetValue(new(MaterialDependencyResolver.MaterialTypeId, idMaterial), out var entry)) continue;
			var material = Hd2MaterialAsset.Read((await payloadReader.ReadPayloadAsync(entry, token).ConfigureAwait(false)).TocData);
			var (baseSlot, opacitySlot) = RegressionTextures.Slots(material);
			if (baseSlot < 0) continue;
			var blended = material.ParentName == "translucent";
			descriptions.Add(new
			{
				id = idMaterial.ToString("x16"),
				baseImage = await TextureAsync(material.TextureIds.ElementAtOrDefault(baseSlot)).ConfigureAwait(false),
				opacity = opacitySlot < 0 ? null : await TextureAsync(material.TextureIds.ElementAtOrDefault(opacitySlot)).ConfigureAwait(false),
				channel = blended || cutout is "alpha" or "alpha-inv" ? "alpha" : "red",
				inverted = !blended && cutout is "alpha-inv" or "rgb-inv",
				blended,
				scale = RegressionTextures.Scalar(material, SourceMaterialConverter.TranslucentOpacityBaseVariableId, 1),
				threshold = RegressionTextures.Scalar(material, SourceMaterialConverter.OpacityThresholdVariableId, 0.5f)
			});
		}

		var frames = new[] { motion.Stand, motion.Rifle }.Concat(motion.Walk).ToArray();
		var input = new
		{
			id,
			materials = descriptions,
			walkFps = RegressionMotion.WalkFps,
			frameBody,
			rigs = rigs.Select(rig =>
			{
				var skin = rig.CreateSkin();
				return new
				{
					bones = rig.Rig.Bones.Select(bone => new
					{
						name = bone.Name ?? $"#{bone.Index}",
						parent = bone.ParentIndex < bone.Index ? (int)bone.ParentIndex : -1,
						head = new[] { bone.WorldOrigin.X, bone.WorldOrigin.Y, bone.WorldOrigin.Z }
					}),
					poses = frames.Select(frame => skin.Palette(frame).Select(Rows))
				};
			})
		};
		await using (var json = File.Create(Path.Combine(work, "pose-input.json")))
			await JsonSerializer.SerializeAsync(json, input, cancellationToken: token).ConfigureAwait(false);

		var start = new ProcessStartInfo(executable) { WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
			RedirectStandardOutput = true, RedirectStandardError = true };
		foreach (var argument in new[] { "--background", "--factory-startup", "--threads", "6", "--python-exit-code", "1", "--python", script, "--", work })
			start.ArgumentList.Add(argument);
		using var process = Process.Start(start) ?? throw new InvalidOperationException("Blender 启动失败。");
		var stdout = process.StandardOutput.ReadToEndAsync();
		var stderr = process.StandardError.ReadToEndAsync();
		try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
		catch (OperationCanceledException)
		{
			try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
			catch (InvalidOperationException) when (process.HasExited) { }
			await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
			await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
			throw;
		}
		var log = (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false));
		if (process.ExitCode != 0 || Deliverables.Any(name => new FileInfo(Path.Combine(work, name)) is not { Exists: true, Length: > 0 }))
			throw new InvalidDataException($"Blender 退出码 {process.ExitCode} · {log[^Math.Min(log.Length, 2400)..]}");
		var sampleFolder = Directory.CreateDirectory(Path.Combine(output, id));
		if ((sampleFolder.Attributes & FileAttributes.ReparsePoint) != 0)
			throw new InvalidDataException($"Blender 输出目录不能是链接：{sampleFolder.FullName}");
		foreach (var name in Deliverables)
			File.Move(Path.Combine(work, name), Path.Combine(sampleFolder.FullName, name), overwrite: true);
		return Deliverables.Select(name => $"{id}/{name}").ToArray();

		async Task<string?> TextureAsync(ulong textureId)
		{
			if (textures.TryGetValue(textureId, out var existing)) return existing;
			if (textureId == 0 || !patch.Entries.TryGetValue(new(MaterialDependencyResolver.TextureTypeId, textureId), out var entry))
			{
				textures.Add(textureId, null);
				return null;
			}
			var payload = await payloadReader.ReadPayloadAsync(entry, token).ConfigureAwait(false);
			var texture = Hd2TextureAsset.Read(payload.TocData, payload.GpuResourceData);
			var rgba = encoder.DecodeToRgba(texture.ToDds());
			var name = $"{textureId:x16}.tga";
			// True-color TGA with top-left origin. Keep the DDS image row order.
			using var image = new BinaryWriter(File.Create(Path.Combine(work, name)));
			image.Write(new byte[] { 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
			image.Write(checked((ushort)texture.Width));
			image.Write(checked((ushort)texture.Height));
			image.Write((byte)32);
			image.Write((byte)0x28);
			for (var pixel = 0; pixel < rgba.Length; pixel += 4)
				(rgba[pixel], rgba[pixel + 2]) = (rgba[pixel + 2], rgba[pixel]);
			image.Write(rgba);
			textures.Add(textureId, name);
			return name;
		}
	}

	private static double[][] Rows(Mat4 m) =>
	[
		[m.M11, m.M12, m.M13, m.M14], [m.M21, m.M22, m.M23, m.M24],
		[m.M31, m.M32, m.M33, m.M34], [m.M41, m.M42, m.M43, m.M44]
	];
}
