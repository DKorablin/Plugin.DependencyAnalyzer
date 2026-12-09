using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using AlphaOmega.Debug;
using AlphaOmega.Debug.CorDirectory.Meta.Reader;
using AlphaOmega.Debug.CorDirectory.Meta.Tables;
using AlphaOmega.Debug.NTDirectory;
using AlphaOmega.Reflection;
using SAL.Flatbed;

namespace Plugin.DependencyAnalyzer.Data
{
	/// <summary>Builds the dependency tree of PE files</summary>
	/// <remarks>
	/// Managed references are resolved by the PEReader <see cref="AssemblyResolver"/> probing rules (folder, subfolders, shared frameworks)
	/// extended with the exact version match and the GAC lookup.
	/// Opened files are released (<see cref="AssemblyResolver.Reset"/>) at the end of every public operation, so analyzed files are not locked between operations.
	/// </remarks>
	internal class LibraryAnalyzer : AssemblyResolver
	{
		private readonly ITraceSource _trace;
		private readonly String _localPath;
		private readonly LibrarySearchType _searchType;
		/// <summary>Options for every opened file: references of such file are resolved by this analyzer</summary>
		private readonly PEReaderOptions _options;
		/// <summary>Full paths of assemblies found in the GAC</summary>
		private readonly HashSet<String> _gacPaths = new HashSet<String>(StringComparer.OrdinalIgnoreCase);

		public Dictionary<String, Library> KnownLibraries { get; } = new Dictionary<String, Library>();

		public Library StartLibrary { get; private set; }

		public LibraryAnalyzer(ITraceSource trace, String path, LibrarySearchType searchType)
			: this(trace, searchType)
		{
			_ = path ?? throw new ArgumentNullException(nameof(path));
			path = Path.GetFullPath(path);//The resolver works with full paths. Paths of the start file and resolved files must be comparable (See: FindAssemblyInLoaded(String))
			if(!File.Exists(path))
				throw new FileNotFoundException("Library not found", path);

			this._localPath = Path.GetDirectoryName(path);
			try
			{
				this.StartLibrary = this.ReadLibrary(path, false);
			} finally
			{
				this.Reset();
			}

			if(this.StartLibrary == null)
				throw new FileLoadException("This file is unreadable", path);
		}

		public LibraryAnalyzer(ITraceSource trace, Library parent, LibrarySearchType searchType)
			: this(trace, searchType)
		{
			_ = parent ?? throw new ArgumentNullException(nameof(parent));

			if(!parent.IsFound)
				throw new FileNotFoundException("Library not found", parent.Path);

			this.StartLibrary = parent;
			this._localPath = Path.GetDirectoryName(parent.Path);
		}

		private LibraryAnalyzer(ITraceSource trace, LibrarySearchType searchType)
		{
			this._trace = trace;
			this._searchType = searchType;
			this._options = new PEReaderOptions() { ResolveAssemblies = true, AssemblyResolver = this, };
		}

		public IEnumerable<Library> GetReferencedLibraries(Library parent)
		{
			//We have to ignore libraries without version because native libraries are added without version information (See: AddToLoaded)
			HashSet<Library> alreadyAdded = new HashSet<Library>();

			foreach(Library lib in this.KnownLibraries.Values)
				if(lib.Reference != null)
					foreach(Library reference in lib.Reference)
						if(reference.Name == parent.Name)//reference.Equals(parent)
							if(alreadyAdded.Add(lib))
								yield return lib;
		}

		/// <summary>Search for unreferenced assemblies in current folder</summary>
		/// <returns>Stream of unreferenced libraries</returns>
		public IEnumerable<Library> FindUnreferencedLibraries()
		{
			try
			{
				foreach(Library library in this.FindUnreferencedLibrariesI())
					yield return library;
			} finally
			{//Runs when the enumeration is finished or the enumerator is disposed
				this.Reset();
			}
		}

		private IEnumerable<Library> FindUnreferencedLibrariesI()
		{
			IEnumerable<String> probing = Directory.EnumerateFiles(this._localPath, "*", SearchOption.TopDirectoryOnly);
			foreach(String filePath in probing)
			{
				Library found = this.FindAssemblyInLoaded(filePath);
				if(found == null)
				{
					Library library = this.ReadLibrary(filePath, false);
					if(library != null)
					{
						if(String.Equals(library.Path, filePath, StringComparison.OrdinalIgnoreCase))
							yield return library;
						else
							this._trace.TraceEvent(TraceEventType.Warning, 10, "Double found. Original: {0} Double:  {1}", library.Path, filePath);
					}
					/*Library library = Library.Load(filePath, false);
					if(library != null)
					{
						library.Reference = new Library[] { };
						yield return library;
					}*/
				}
			}
		}

		public void FindAllLibrariesInCurrentFolder()
		{
			try
			{
				IEnumerable<String> probing = Directory.EnumerateFiles(this._localPath, "*", SearchOption.TopDirectoryOnly);
				foreach(String file in probing)
					this.ReadLibrary(file, false);
			} finally
			{
				this.Reset();
			}
		}

		/// <summary>Opens the PE file and reads it with all references</summary>
		/// <param name="filePath">Path to the PE file</param>
		/// <param name="isSystem">File is stored in the shared location</param>
		/// <returns>Read library or null if the file is not a valid PE file</returns>
		private Library ReadLibrary(String filePath, Boolean isSystem)
		{
			using(PEFile file = new PEFile(filePath, StreamLoader.FromFile(filePath), this._options))
				return this.ReadLibrary(file, isSystem);
		}

		/// <summary>Reads the opened PE file with all references</summary>
		/// <param name="file">Opened PE file. It is not disposed here: the file can be owned by the resolver</param>
		/// <param name="isSystem">File is stored in the shared location</param>
		/// <returns>Read library or null if the file is not a valid PE file</returns>
		private Library ReadLibrary(PEFile file, Boolean isSystem)
		{
			if(!file.Header.IsValid)
				return null;

			Library library = new Library(file, isSystem);
			Library loaded = this.FindAssemblyInLoaded(library.Name, library.Version);
			if(loaded != null)
				return loaded;//We found library in different location. Ex: C:\Folder\My.dll & C:\Folder\My_.dll

			this.AddToLoaded(library);
			if(file.ComDescriptor != null && !file.ComDescriptor.IsEmpty)
				library.Reference = this.ReadReferences(file);
			else if(file.Import.IsEmpty == false)//Native library
				library.Reference = this.ReadImportTable(file);
			else
				library.Reference = new Library[] { };
			return library;
		}

		private Library[] ReadImportTable(PEFile file)
		{
			String rootFolder = Path.GetDirectoryName(file.Source);
			List<Library> result = new List<Library>();

			foreach(ImportModule importModule in file.Import)
			{
				Library lib = this.FindLibraryInPath2(rootFolder, importModule.ModuleName);
				if(lib != null)
					result.Add(lib);
			}

			return result.ToArray();
		}

		private Library[] ReadReferences(PEFile file)
		{
			var tables = file.ComDescriptor.MetaData.StreamTables;
			List<Library> result = new List<Library>((Int32)(tables.AssemblyRef.Table.RowsCount + tables.ModuleRef.Table.RowsCount));
			String rootFolder = Path.GetDirectoryName(file.Source);

			if((this._searchType & LibrarySearchType.AssemblyRef) == LibrarySearchType.AssemblyRef)
				foreach(AssemblyRefRow asmRef in tables.AssemblyRef)
				{//Search for assemblies added via References
					AssemblyName assembly = asmRef.AssemblyName;

					Library lib = this.FindAssemblyInLoaded(assembly.Name, assembly.Version)
						?? this.ResolveAssembly(asmRef);

					if(lib == null)//Assembly not found. Adding empty reference
					{
						lib = new Library(null, asmRef.Name, asmRef.Version, assembly, false);
						this.AddToLoaded(lib);
					} else if(lib.IsSystem && (this._searchType & LibrarySearchType.Gac) != LibrarySearchType.Gac)
						continue;//Assembly from GAC, but such assemblies, according to the search condition - skip

					result.Add(lib);
				}

			if((this._searchType & LibrarySearchType.ModuleRef) == LibrarySearchType.ModuleRef)
				foreach(ModuleRefRow module in tables.ModuleRef)
				{//Search for libraries added via DllImportAttribute
					if(String.IsNullOrWhiteSpace(module.Name))
						continue;

					Library lib = this.FindLibraryInPath2(rootFolder, module.Name);
					if(lib != null)
						result.Add(lib);
				}

			return result.ToArray();
		}

		private Library FindAssemblyInLoaded(String name, Version version)
		{
			String key = version == null
				? name
				: String.Join(" ", name, version.ToString());

			Library result = this.KnownLibraries.TryGetValue(key, out result) ? result : null;
			return result;
		}

		private Library FindAssemblyInLoaded(String path)
		{
			foreach(Library loaded in this.KnownLibraries.Values)
				if(loaded.Path == path)
					return loaded;
			return null;
		}

		private void AddToLoaded(Library library)
		{
			String key = library.Version == null
				? library.Name
				: String.Join(" ", library.Name, library.Version.ToString());

			this.KnownLibraries.Add(key, library);

			//We're adding libraries without version, because native libraries are referenced only by name
			if(library.IsFound && library.Version != null && library.Assembly == null)
				this.KnownLibraries.Add(library.Name, library);
		}

		/// <summary>Finds the referenced assembly using this resolver (see <see cref="GetProbingPaths"/> and <see cref="IsMatch"/>)</summary>
		/// <param name="asmRef">Assembly reference from the file opened with <see cref="_options"/></param>
		/// <returns>Read library or null if the assembly is not found</returns>
		private Library ResolveAssembly(AssemblyRefRow asmRef)
		{
			PEFile resolved = new AssemblyRefReader(asmRef).File;//Calls this.Resolve(...) with the file that owns the reference
			return resolved == null
				? null
				: this.ReadLibrary(resolved, this.IsSystemFile(resolved));
		}

		/// <summary>Probes the folder and subfolders of the requesting file, then the GAC, and then .NET shared frameworks</summary>
		/// <remarks>
		/// The GAC is probed before shared frameworks: .NET shared frameworks contain facades with the same identity as .NET Framework assemblies
		/// (Ex: mscorlib, System 4.0.0.0 with the ECMA token), so .NET Framework references would be resolved to facades otherwise.
		/// </remarks>
		/// <inheritdoc/>
		protected override IEnumerable<String> GetProbingPaths(AssemblyName reference, PEFile requestingFile)
		{
			foreach(String path in this.GetLocalProbingPaths(reference, requestingFile))
				yield return path;

			String gacPath = this.QueryGac(reference);
			if(gacPath != null)
				yield return gacPath;

			foreach(String path in this.GetSharedFrameworkProbingPaths(reference))
				yield return path;
		}

		/// <summary>Requires the exact referenced version (the built-in resolver accepts the same or newer version)</summary>
		/// <inheritdoc/>
		protected override Boolean IsMatch(AssemblyName reference, AssemblyRow definition)
			=> base.IsMatch(reference, definition)
				&& (reference.Version == null || definition.Version == reference.Version);

		/// <summary>Searches for the assembly in the GAC</summary>
		/// <param name="reference">Name of the referenced assembly</param>
		/// <returns>Full path to the assembly in the GAC or null if not found</returns>
		private String QueryGac(AssemblyName reference)
		{
			AssemblyName assembly = (AssemblyName)reference.Clone();//Reference is not changed by the hack below
			if(assembly.CultureInfo != null && assembly.CultureInfo.LCID == CultureInfo.InvariantCulture.LCID)
				assembly.CultureInfo = null;//HACK: There is a cultureless assembly in GAC

			String path;
			try
			{
				path = AssemblyCache.QueryAssemblyInfo(assembly.FullName);
			} catch(FileNotFoundException)
			{
				return null;
			} catch(FileLoadException)
			{
				return null;
			}

			path = Path.GetFullPath(path);
			this._gacPaths.Add(path);
			return path;
		}

		/// <summary>Checks that the resolved assembly is stored in the shared location (GAC or .NET shared framework)</summary>
		/// <param name="file">File returned by the resolver</param>
		/// <returns>File is a system assembly</returns>
		private Boolean IsSystemFile(PEFile file)
		{
			String path = file.Source;
			if(this._gacPaths.Contains(path))
				return true;

			foreach(String folder in this.SharedFrameworkFolders)
				if(path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
					return true;
			return false;
		}

		private Library FindLibraryInPath2(String rootFolder, String moduleName)
		{
			moduleName = moduleName.ToLowerInvariant();
			Library lib = this.FindAssemblyInLoaded(moduleName, null)
				?? this.FindLibraryInPath(rootFolder, moduleName);

			if(lib == null)
			{
				if(Path.GetExtension(moduleName) == String.Empty)//If library without extension, then trying to add extension and search with it
					lib = this.FindLibraryInPath2(rootFolder, moduleName + ".dll");//Trying to add recursively and it will be added to loaded collection
				else if(!String.Equals(rootFolder, this._localPath, StringComparison.OrdinalIgnoreCase))
					lib = this.FindLibraryInPath2(this._localPath, moduleName);//System library can reference to library that stored locally. Ex:kernel32.dll -> api-ms-win-core-file-l1-2-0.dll; But location is near devenv.exe
				else
				{//Library not found. Adding empty reference
					lib = new Library(null, moduleName, null, null, false);
					this.AddToLoaded(lib);
				}
			} else if(lib.IsSystem && (this._searchType & LibrarySearchType.NativeSystem) != LibrarySearchType.NativeSystem)
				return null;//Libraries from %WINDIR%, but we skip such libraries because search terms
			return lib;
		}

		private Library FindLibraryInPath(String rootFolder, String fileName)
		{
			String path = Path.Combine(rootFolder, fileName);
			if(File.Exists(path))
			{
				Boolean isSystem = String.Equals(rootFolder, Environment.GetFolderPath(Environment.SpecialFolder.System), StringComparison.OrdinalIgnoreCase);
				return this.ReadLibrary(path, isSystem);
			} else
			{
				path = Shared.NativeWrapper.SearchPath(fileName);
				if(path == null)
					return null;
				else
				{
					Boolean isSystem = String.Equals(Path.GetDirectoryName(path), Environment.GetFolderPath(Environment.SpecialFolder.System), StringComparison.OrdinalIgnoreCase);
					return this.ReadLibrary(path, isSystem);
				}
			}
		}
	}
}