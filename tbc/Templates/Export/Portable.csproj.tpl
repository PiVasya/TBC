<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <DefineConstants>$(DefineConstants);TBC_PORTABLE</DefineConstants>
    <DefaultItemExcludes>$(DefaultItemExcludes);Storage/**/bin/**;Storage/**/obj/**</DefaultItemExcludes>
    <PublishTrimmed>false</PublishTrimmed>
    <DebugType>none</DebugType>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Telegram.Bot" Version="22.4.2" />
    <PackageReference Include="System.Security.Cryptography.ProtectedData" Version="10.0.0" />
    <Compile Remove="Storage/**/*.cs" />
    <ProjectReference Include="Storage/BotStorage.csproj" />
    <Content Remove="wwwroot/**/*" />
    <EmbeddedResource Include="wwwroot/*" LogicalName="TbcAssets.%(Filename)%(Extension)" />
  </ItemGroup>
</Project>
