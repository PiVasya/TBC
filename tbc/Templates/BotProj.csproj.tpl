<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Telegram.Bot" Version="22.4.2" />
    <Compile Remove="Storage/**/*.cs" />
    <ProjectReference Include="Storage/BotStorage.csproj" />
  </ItemGroup>
</Project>
