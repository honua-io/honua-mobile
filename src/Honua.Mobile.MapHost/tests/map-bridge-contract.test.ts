import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import ts from 'typescript';
import { describe, expect, it } from 'vitest';

const repoRoot = resolve(__dirname, '../../..');
const csharpProtocolPath = resolve(
  repoRoot,
  'src/Honua.Mobile.Maui.Maps/Bridge/HonuaMapBridgeProtocol.cs',
);
const csharpContractsPath = resolve(
  repoRoot,
  'src/Honua.Mobile.Maui.Maps/Contracts/HonuaMapContracts.cs',
);
const tsContractPath = resolve(repoRoot, 'src/Honua.Mobile.MapHost/src/map-bridge-contract.ts');
const tsBridgePath = resolve(repoRoot, 'src/Honua.Mobile.MapHost/src/map-host-bridge.ts');

function toCamelCase(name: string): string {
  return name.charAt(0).toLowerCase() + name.slice(1);
}

interface CSharpPolymorphicContract {
  derivedTypes: Map<string, string>;
  recordProperties: Map<string, Set<string>>;
  recordPropertyTypes: Map<string, Map<string, string>>;
}

function parseCSharpBridgeContract(source: string): CSharpPolymorphicContract {
  const hostAndClientSections = new Map<string, Map<string, string>>();
  const polymorphicRegex =
    /((?:\[JsonDerivedType\([^\]]+\)\]\s*)+)public\s+abstract\s+record\s+(\w+)\s*\{([\s\S]*?)\n\}/g;

  for (const match of source.matchAll(polymorphicRegex)) {
    const attrBlock = match[1];
    const baseName = match[2];
    const map = new Map<string, string>();
    for (const derived of attrBlock.matchAll(
      /\[JsonDerivedType\(\s*typeof\((\w+)\)\s*,\s*"([^"]+)"\s*\)\]/g,
    )) {
      map.set(derived[2], derived[1]);
    }
    hostAndClientSections.set(baseName, map);
  }

  const recordProperties = new Map<string, Set<string>>();
  const recordPropertyTypes = new Map<string, Map<string, string>>();

  // Match positional and body-based public records in HonuaMapBridgeProtocol.cs
  const recordHeaderRegex =
    /public\s+(?:sealed|abstract)\s+record\s+(\w+)(?:\s*\(([\s\S]*?)\))?(?:\s*:\s*(\w+))?\s*\{([\s\S]*?)\n\}/g;

  for (const match of source.matchAll(recordHeaderRegex)) {
    const recordName = match[1];
    const primaryCtorParams = match[2] ?? '';
    const baseRecordName = match[3];
    const body = match[4] ?? '';

    const props = new Set<string>();
    const propTypes = new Map<string, string>();

    if (primaryCtorParams.trim()) {
      for (const rawParam of splitTopLevelComma(primaryCtorParams)) {
        const cleaned = rawParam
          .replace(/\[[^\]]+\]/g, '')
          .replace(/\s*=.*$/, '')
          .trim();
        const tokens = cleaned.split(/\s+/);
        const paramName = tokens.at(-1);
        const paramType = tokens.slice(0, -1).join(' ');
        if (paramName) {
          const camel = toCamelCase(paramName);
          props.add(camel);
          propTypes.set(camel, paramType);
        }
      }
    }

    for (const propMatch of body.matchAll(
      /public\s+(?:required\s+)?([\w<>?,\s[\]]+?)\s+(\w+)\s*\{\s*get;\s*init;\s*\}/g,
    )) {
      const propType = propMatch[1].trim();
      const camel = toCamelCase(propMatch[2]);
      props.add(camel);
      propTypes.set(camel, propType);
    }

    if (baseRecordName && recordProperties.has(baseRecordName)) {
      for (const baseProp of recordProperties.get(baseRecordName)!) {
        props.add(baseProp);
      }
      for (const [k, v] of recordPropertyTypes.get(baseRecordName) ?? []) {
        propTypes.set(k, v);
      }
    }

    recordProperties.set(recordName, props);
    recordPropertyTypes.set(recordName, propTypes);
  }

  const allDerived = new Map<string, string>();
  for (const [baseName, map] of hostAndClientSections) {
    for (const [disc, cls] of map) {
      allDerived.set(`${baseName}:${disc}`, cls);
    }
  }

  return { derivedTypes: allDerived, recordProperties, recordPropertyTypes };
}

function splitTopLevelComma(input: string): string[] {
  const parts: string[] = [];
  let depth = 0;
  let start = 0;
  for (let i = 0; i < input.length; i++) {
    const ch = input[i];
    if (ch === '<' || ch === '(' || ch === '[') depth++;
    else if (ch === '>' || ch === ')' || ch === ']') depth--;
    else if (ch === ',' && depth === 0) {
      parts.push(input.slice(start, i));
      start = i + 1;
    }
  }
  parts.push(input.slice(start));
  return parts.filter(p => p.trim().length > 0);
}

function parseCSharpEnumValues(source: string, enumName: string): Set<string> {
  const match = new RegExp(`public\\s+enum\\s+${enumName}\\s*\\{([\\s\\S]*?)\\n\\}`).exec(source);
  if (!match) throw new Error(`Could not find C# enum ${enumName}`);
  const body = match[1]
    .replace(/\/\/\/.*$/gm, '')
    .replace(/\/\/.*$/gm, '');
  const values = new Set<string>();
  for (const token of body.split(',')) {
    const name = token.trim().split(/\s|=/)[0];
    if (name) values.add(name);
  }
  return values;
}

function inspectTypeScriptContract() {
  const program = ts.createProgram([tsContractPath], {
    strict: true,
    target: ts.ScriptTarget.ES2022,
    module: ts.ModuleKind.ESNext,
    moduleResolution: ts.ModuleResolutionKind.Bundler,
  });
  const checker = program.getTypeChecker();
  const sourceFile = program.getSourceFile(tsContractPath);
  if (!sourceFile) throw new Error('Failed to load map-bridge-contract.ts');

  const moduleSymbol = checker.getSymbolAtLocation(sourceFile);
  if (!moduleSymbol) throw new Error('Failed to resolve module symbol');
  const exports = checker.getExportsOfModule(moduleSymbol);

  const getExportedType = (name: string): ts.Type => {
    const sym = exports.find(e => e.getName() === name);
    if (!sym) throw new Error(`Missing exported type ${name} in map-bridge-contract.ts`);
    return checker.getDeclaredTypeOfSymbol(sym);
  };

  const getUnionMessages = (unionName: string): Map<string, Set<string>> => {
    const unionType = getExportedType(unionName);
    const result = new Map<string, Set<string>>();
    const members = unionType.isUnion() ? unionType.types : [unionType];
    for (const member of members) {
      const typeProp = member.getProperty('type');
      if (!typeProp) continue;
      const propType = checker.getTypeOfSymbolAtLocation(typeProp, sourceFile);
      if (!propType.isStringLiteral()) continue;
      const propNames = new Set(member.getProperties().map(p => p.getName()));
      result.set(propType.value, propNames);
    }
    return result;
  };

  const getInterfaceProps = (name: string): Set<string> => {
    const type = getExportedType(name);
    return new Set(type.getProperties().map(p => p.getName()));
  };

  const getStringUnionValues = (name: string): Set<string> => {
    const type = getExportedType(name);
    if (!type.isUnion()) throw new Error(`Expected ${name} to be a string literal union`);
    const values = new Set<string>();
    for (const t of type.types) {
      if (t.isStringLiteral()) values.add(t.value);
    }
    return values;
  };

  return {
    hostMessages: getUnionMessages('HostMessage'),
    clientMessages: getUnionMessages('ClientMessage'),
    getInterfaceProps,
    getStringUnionValues,
  };
}

describe('C# <-> TypeScript map bridge contract parity', () => {
  const csharpProtocol = readFileSync(csharpProtocolPath, 'utf8');
  const csharpContracts = readFileSync(csharpContractsPath, 'utf8');
  const tsBridgeSource = readFileSync(tsBridgePath, 'utf8');
  const csharp = parseCSharpBridgeContract(csharpProtocol);
  const tsContract = inspectTypeScriptContract();

  it('keeps every C# HonuaBridgeHostMessage command and serialized property wired in TypeScript', () => {
    const csharpHostTypes = [...csharp.derivedTypes.entries()]
      .filter(([key]) => key.startsWith('HonuaBridgeHostMessage:'))
      .map(([key, cls]) => [key.slice('HonuaBridgeHostMessage:'.length), cls] as const);

    expect([...tsContract.hostMessages.keys()].sort()).toEqual(
      csharpHostTypes.map(([disc]) => disc).sort(),
    );

    for (const [discriminator, csharpRecordName] of csharpHostTypes) {
      const csharpProps = new Set(csharp.recordProperties.get(csharpRecordName) ?? []);
      csharpProps.add('type');
      const tsProps = tsContract.hostMessages.get(discriminator);
      expect(tsProps, `Missing TS HostMessage variant '${discriminator}'`).toBeDefined();
      expect([...tsProps!].sort(), `Property drift on HostMessage '${discriminator}' (${csharpRecordName})`).toEqual(
        [...csharpProps].sort(),
      );
    }
  });

  it('dispatches every HostMessage discriminator in MapHostBridge', () => {
    const dispatched = new Set<string>();
    if (/message\.type\s*===\s*'init'/.test(tsBridgeSource)) {
      dispatched.add('init');
    }
    for (const match of tsBridgeSource.matchAll(/case\s+'([^']+)'\s*:/g)) {
      dispatched.add(match[1]);
    }

    for (const discriminator of tsContract.hostMessages.keys()) {
      expect(dispatched.has(discriminator), `MapHostBridge.dispatch does not handle '${discriminator}'`).toBe(true);
    }
  });

  it('keeps every C# HonuaBridgeClientMessage event and serialized property matched in TypeScript', () => {
    const csharpClientTypes = [...csharp.derivedTypes.entries()]
      .filter(([key]) => key.startsWith('HonuaBridgeClientMessage:'))
      .map(([key, cls]) => [key.slice('HonuaBridgeClientMessage:'.length), cls] as const);

    expect([...tsContract.clientMessages.keys()].sort()).toEqual(
      csharpClientTypes.map(([disc]) => disc).sort(),
    );

    for (const [discriminator, csharpRecordName] of csharpClientTypes) {
      const csharpProps = new Set(csharp.recordProperties.get(csharpRecordName) ?? []);
      csharpProps.add('type');
      const tsProps = tsContract.clientMessages.get(discriminator);
      expect(tsProps, `Missing TS ClientMessage variant '${discriminator}'`).toBeDefined();
      expect([...tsProps!].sort(), `Property drift on ClientMessage '${discriminator}' (${csharpRecordName})`).toEqual(
        [...csharpProps].sort(),
      );
    }
  });

  it('keeps shared nested DTO shapes and enum string literals aligned across C# and TypeScript', () => {
    const dtoPairs: Array<[string, string]> = [
      ['HonuaBridgeCoordinate', 'Coordinate'],
      ['HonuaBridgeScreenPoint', 'ScreenPoint'],
      ['HonuaBridgeBounds', 'Bounds'],
      ['HonuaBridgeCameraState', 'Camera'],
      ['HonuaBridgeViewportTransform', 'ViewportTransform'],
      ['HonuaBridgeRenderedFeature', 'RenderedFeature'],
      ['HonuaBridgeLayerDescriptor', 'LayerDescriptor'],
      ['HonuaBridgeAnnotationStyle', 'AnnotationStyle'],
      ['HonuaBridgeAnnotationDescriptor', 'Annotation'],
    ];

    for (const [csharpDto, tsDto] of dtoPairs) {
      const csharpProps = csharp.recordProperties.get(csharpDto);
      expect(csharpProps, `Missing C# DTO ${csharpDto}`).toBeDefined();
      expect(
        [...tsContract.getInterfaceProps(tsDto)].sort(),
        `Property drift between ${csharpDto} and ${tsDto}`,
      ).toEqual([...csharpProps!].sort());
    }

    expect([...tsContract.getStringUnionValues('UserLocationTrackingMode')].sort()).toEqual(
      [...parseCSharpEnumValues(csharpContracts, 'HonuaUserLocationTrackingMode')].sort(),
    );
    expect([...tsContract.getStringUnionValues('MapErrorCode')].sort()).toEqual(
      [...parseCSharpEnumValues(csharpContracts, 'HonuaMapErrorCode')].sort(),
    );
  });
});
