# ADR 0107: Semantic static dependency planning

## Status

Accepted, 2026-10-15, for the internal first slice of RT-022; extended 2026-11-07
for bounded constructor introduction and explicit existing-field reuse,
2026-11-26 for authored partial declarations, and 2026-11-27 for single-rooted
acyclic `: this(...)` constructor chains in new-field introduction. Explicit
parameter bindings, property presets, constructor chains during existing-field
reuse, and public host admission remain separate delivery gates.

## Context

Replacing a static callee with an injected receiver changes more than a member
name. A textual match can select a user lookalike, change argument binding or
leave an undefined receiver. Compilation alone cannot establish that an
arbitrary reader has the BCL API's behavior.

## Decision

Keep the versioned mapping and plan contracts in Core and preparation in a
shared service. A mapping supplies exact source and target documentation and
assembly identities, an existing field, explicit project/type/site selection,
the source fingerprint, and caller-declared behavioral preconditions with
contract evidence. No third-party adapter or host framework enters Core.

The initial grammar maps ordinary static method invocations to ordinary
instance methods, retaining the original ordered arguments. Verify the actual
receiver, target, parameter associations, conversions and nested argument
bindings in the candidate. Unsupported contexts or declarations block the whole
selection; callers may explicitly narrow site selection. Report every inventoried
source reference with a stable disposition and complete changed document text.

Use authoritative acquisition of the original solution for scope evidence.
Inventory authored and generated references, refuse selected generated sites,
and refuse candidate-induced generated output changes. Candidate compilation
does not create a new acquisition receipt. Reacquisition for a transformed
solution uses a fresh workspace and manifest.

Return the existing `PreparedChangeSet` without invoking a writer. Source and
mapping fingerprints bind the proposal to its inputs. Structural proof remains
separate from receiver lifetime/non-null assumptions and adapter exception,
encoding, cancellation and resource-ownership behavior. The engine requires
these declarations; it does not certify supplied evidence or arbitrary adapter
equivalence.

### Checks shared by the mapping service, reuse and introduction

These checks protect behavior that binding the selected calls cannot show. The
mapping service reports its blockers as `selection.<kind>` and the introduction
service, which also prepares existing-field reuse, as `introduction.<kind>`.

A source or target method whose calls the compiler can omit refuses as
`mapping`: a `[Conditional]` method, an override that inherits the attribute, or a
partial method without an implementation. The compiler drops such a call together
with its argument evaluation, so mapping from one makes a dropped call run, and
mapping to one drops a call that ran.

A plan is verified in one configuration, but its text is compiled in all of them.
Other preprocessor symbols can bind a selected call to another type, omit it, or
remove the member it needs, so these refuse as `conditional-compilation`:

- every outermost `#if` in a document that declares the consumer, the type that
  contains the source or target method, the receiver type, or a base type,
  interface or containing type of any of them;
- an outermost `#if` anywhere in the selected project or a project it depends on
  when one of its branches declares a class, struct, interface or record with the
  name of one of those types or of a qualifier in a selected call, or, in the
  selected project, contains a global using; and
- every `#if` in a document the plan changes.

Each blocker is anchored at its directive. The check compares text and refuses
conservatively; it does not compile the other configuration. It does not follow
the types of a call's arguments, or conditional text that changes a method some
other call in a changed document uses, such as a parameter that takes
`[CallerLineNumber]` only under another symbol.

Every changed document must also keep its compiler-supplied values and render to
the verified tree. The `rendering`, `compiler-defaults`, `compiler-invocations`,
`compiler-collection` and `compiler-pattern` rules below apply to all three.

A selected call inside a lambda, local function or query clause refuses
(`mapping.unsupported` or `introduction.context`), because the replacement would
capture the consumer, and a query provider could read the replaced method from the
expression tree. A query's initial source runs where it stands and stays eligible.

### Bounded constructor introduction

Keep introduction separate from the original existing-field contract while sharing
the exact invocation rewriter and candidate-binding checks. One acquired original
solution owns the selection, source anchors, constructor/value closure and receipt.
Verify that original authority remains unchanged after constructing the candidate;
a compiling candidate cannot replace or upgrade its acquisition evidence.

The initial supported closure is one internal sealed, nongeneric, top-level class
with one or more authored partial declarations in the selected project (requiring
`partial` on all declarations when split across multiple declarations) and either
one ordinary unchained, non-partial instance constructor or a single-rooted
acyclic `: this(...)` chain of ordinary block-bodied, non-partial instance
constructors (each without `: base()`, attributes, `__arglist`
varargs, expression bodies, or optional, `params`, `ref`, `in` or `out`
parameters), and no static constructor, including the implicit one a static
field initializer creates. Every declaration
must be authored with an unambiguous absolute Roslyn path in the selected
project (no source-generated, linked/shared cross-project, primary-constructor,
or base-list declarations), and it has no custom base type, interfaces or
attributes of any kind. An assembly with `InternalsVisibleTo` refuses as
`introduction.type-shape`, because a friend assembly outside the solution could
construct the class.
Declaration scanning and escape analysis evaluate all authored declarations in
deterministic `(FilePath, SpanStart)` order, checking field-name collisions
across every part and constructor-parameter name collisions across every
constructor, and emitting unique file-qualified blocker identifiers across
partial and caller documents. Selected calls inside constructor initializers
refuse atomically (`introduction.context`), while selected calls in ordinary
forwarding constructor bodies rewrite alongside instance methods. Cyclic
constructor chains (for example `CS0768`) render workspace completeness `Partial`
and block atomically as `introduction.acquisition` before closure mutation
without a candidate. The private
readonly field and first-statement assignment are introduced only into the root
constructor's owning declaration; every constructor appends the dependency
parameter, every forwarding `: this(...)` initializer forwards that parameter
without duplicating the field assignment in its body, every explicit caller is
rewired to its exact target overload, `SymbolFinder.FindReferencesAsync` admits
consumer type hits only at admitted creations, the `var` keyword of an admitted
creation's confined local, and the `this` keyword of admitted forwarding
initializers (so `nameof(Consumer)` or `typeof(Consumer)`, even inside an
initializer, refuses as `introduction.type-use`), and
`VerifyAsync` emits `ConstructorForwarding` closure
records anchored at each `ConstructorInitializerSyntax` while rejecting
corrupted forwarding arguments, reader forwarding, duplicate assignments,
parameter mismatches, or wrong caller overloads. Appended reader parameters
remain ordinary required values, and forwarding bodies cannot write or escape
the introduced field by reference. Assignment targets are checked semantically,
including deconstruction. A by-reference argument blocks when it exposes the
reader field itself; passing the result of a call that reads the field is allowed.
An array index may read through the reader without writing its storage;
`__makeref` and ref-local exposure of the reader field are refused. Candidate
field references are authorized only as the first root assignment target or the
receiver of the exact mapped target call at a selected site; other compiled uses,
including a second root write, increment, or unsafe address escape, block the
candidate. The introduced field declaration cannot have an initializer.
Bound argument comparison includes compiler-supplied constants such as
`CallerLineNumber` in initializers, constructor bodies, indexers, collection
initializers, invocations, and object creations throughout each changed
document. The comparison walks operation roots and inspects omitted default
arguments, without treating unrelated implicit operations such as delegate
creation as changed arguments. A changed value blocks the entire candidate;
ordinary `nameof` and unchanged implicit defaults remain admissible. Caller
information the introduction does not move (a line in another document, a
constructor's `CallerMemberName`, a `CallerArgumentExpression` of unchanged
text) stays admissible. A selected call passed to a `CallerArgumentExpression`
parameter refuses, because mapping it changes the expression text the compiler
supplies. Contextual
keyword reader names are escaped as expressions without changing their bound
parameter identity; reserved keywords refuse as `introduction.names`.
Control-flow graphs supply the bound compiler-generated invocations and their
arguments from method, constructor, accessor, and initializer operation roots,
including nested local and anonymous functions. Candidate verification compares
the generated target and compiler-supplied defaults across changed documents,
so shifted values from `using` declarations, asynchronous disposal, or
enumeration block atomically. Explicit arguments may contain an authorized
selected call, which is verified at its own mapping site.
An unused optional disposal overload does not block when the compiler binds a
parameterless overload. Function-pointer, implicit `params` array or collection,
reduced extension receiver, and `dynamic` calls in constructor bodies remain
admissible when their outer syntax and semantic shape are preserved recursively
around an aligned, annotated selected call replacement, unless a `params`
collection's hidden `Add` takes caller information (see below).
Implicit arguments that wrap user-written syntax (`ArgumentKind.ParamArray`,
`ArgumentKind.ParamCollection`, and the implicit receiver argument of a reduced
extension call) preserve parameter ordinal, kind, conversions, and value types
while allowing only an aligned annotated selected invocation replacement inside
their value; compiler-supplied `ArgumentKind.DefaultValue` arguments still
require full value-binding equality. An `__arglist(...)` argument list has no
bound operation of its own, so its arguments are compared by syntax and type.
Collections and list patterns need a conservative
exception. IOperation exposes the arguments of a collection's constructor or
static builder method, so the default-value comparison checks their caller
information exactly, but it hides the `Add` call each element lowers to. The
check walks collection operations, so it also covers an implicit C# 13 `params`
collection, which has no collection-expression syntax. Any collection in a
changed document whose in-scope `Add` candidates, including extensions and, for
a type-parameter target, members found through its constraints, declare a
`CallerLineNumber`, `CallerFilePath`, `CallerMemberName`, or
`CallerArgumentExpression` parameter blocks the candidate atomically, even when
its values would not move. Arrays, spans and interface targets (which the
compiler builds itself), collections with a static builder (which replaces
`Add`), ordinary `Add` methods, collections in unchanged documents, and
caller-information constructors or builders whose values do not move remain
admissible. Two more constructs hide calls in the same way and refuse on the same
terms. A spread element hides its enumeration, so it refuses when an in-scope
`GetEnumerator` candidate, or the `Dispose` method of the enumerator it returns,
takes caller information; this applies to every target type, including arrays. A
list or slice pattern hides its indexer's arguments, so it refuses when the
indexer it binds takes caller information.
Each compiler-value blocker has its own code and points at the first differing
site in the original document: `compiler-arguments` for constructor bodies (or
the original body, when the candidate only adds calls), `compiler-defaults` for
omitted defaults, `compiler-invocations` for compiler-generated invocations,
`compiler-collection` for each refused collection or spread element, and
`compiler-pattern` for each refused list or slice pattern. A site that analysis
reaches more than once, such as an aliased type reference, is reported once, so
blocker identifiers are unique within a plan.
Hosts publish document text, not the verified syntax tree. Every changed
document's text must parse back, without syntax errors, to the same sequence of
nodes, tokens and directives, by kind and position, as the verified tree;
otherwise the candidate refuses as `introduction.rendering`
anchored at the document. For example, an appended parameter or argument lands
before directive trivia that ends the list, so the text would put the directive
mid-line.
Dynamic invocations also check receiver expressions with
the same recursive outer-expression and semantic-replacement check alongside
their dynamic member, instance, type-argument, and argument checks.
Constructor documentation IDs must be unique within the selected type; aliased
overloads with colliding IDs receive a typed refusal before chain traversal.
Candidate verification compares method parameter types and recursively includes
array elements, constructed generic arguments and containing types, pointer
targets, and function-pointer signatures with assembly identity, so a compiling
same-named type substitution from another assembly cannot pass as unchanged.
The selected class must not declare its own destructor/finalizer: runtime
finalization cannot be confined to the declared dependency lifetime. Refuse such
types before constructing a candidate; no general finalizer or runtime lifetime
proof is attempted. An unrelated nested type's finalizer does not make the
selected class finalizable.
Every construction must belong to a known ordinary synchronous caller, receive
an explicitly selected existing parameter of the exact dependency type, and use
the consumer as a confined local. A confined local is the only variable of a
`var` declaration without `using` or `await`, initialized by the creation, and
every use of it is the receiver of a direct call to a non-static, non-generic
method that the consumer itself declares, without the `virtual` modifier, and that
returns neither by reference nor the consumer type, outside lambdas, local
functions and query clauses. An override the consumer declares, such as its own
`ToString`, may be called; an inherited one may not. Unsupported type uses, generated/shared contexts,
source-visible reflection or runtime activation, and escaped values refuse
introduction. The reflection guard scans every name in the solution's source. It
refuses the methods of `Activator`, `Type`, `FormatterServices`,
`RuntimeHelpers`, `ActivatorUtilities`, the runtime binder's `Binder` and any
reflection type; `Expression.New` and every `Expression` factory with a string
parameter whose name ends in `Name`, such as `Property(expression, "Assembly")` or
`Call(expression, "CreateInstance", ...)`; `AppDomain.CreateInstance*`; and
`UnsafeAccessorType`. Reflection types are those in `System.Reflection` and its
child namespaces, except `System.Reflection.Metadata` and
`System.Reflection.PortableExecutable`, which read assembly files as data and
construct nothing. The guard also refuses any method, property, field, parameter or
local whose type is or contains a `System.Reflection` object, such as
`Type.Assembly`, because other code can scan that object, any other
non-descriptive property of `Type` or a reflection type, and any event of a
reflection type. A member of a `dynamic` receiver binds at run time to whatever
the receiver holds, so it refuses when any instance member that the guard
refuses carries its name, for example `type.Assembly` on a `dynamic` value that
holds a `Type`. Every name that `object` declares, such as `ToString` or
`GetType`, stays admissible, even where a reflection type declares it too. This name match also refuses some
harmless late-bound members, such as `Value` or `Invoke`, which reflection types
also declare. Applying a reflection attribute (including the assembly
attributes the SDK generates) and reading descriptive data such as `Type.Name`,
`Type.IsValueType` or a `BindingFlags` value stay admissible, because they
cannot reach a constructor.
This guard is a source scan, not a proof that no activation exists. It cannot see
activation inside a referenced library: a container that scans an assembly it
finds through a type argument, or a serializer given a type name as a string,
can still construct the class. Review such use separately before applying a
plan.
Text in an inactive `#if` branch is not compiled, so none of these checks see
what another configuration constructs. Beyond the shared rules, introduction
therefore refuses inactive text anywhere in the solution, as
`introduction.conditional-compilation` anchored at the start of that text, when an
identifier or string in it names the consumer or `InterceptsLocation`, or, in the
selected project, `InternalsVisibleTo`. A string counts when its value or its
spelling contains the name. An interpolated string is compared only as spelled, so
a name it assembles from parts or escapes is not found. (An active alias of the
consumer already refuses as `introduction.type-use`.) Inactive reflection that
never names the consumer, in an unchanged document that does not declare it,
remains outside the scan. An authored `InterceptsLocation` attribute anywhere in
the solution refuses as `introduction.interceptor`, because it names a source
position the introduction can move. A generated interceptor whose location moves
changes the generator's output, which the generator-output drift check refuses.
Name collisions refuse rather than invent names or caller values.

Introduce a private readonly field, append the constructor parameter and its
caller arguments, and assign the field before the original constructor body.
Preserve original argument evaluation order and verify the actual candidate field,
constructor, assignment and every caller binding. Original consumer escape checks
also cover implicit functions and state machines. Explicit `base` receivers
belong to the selected consumer when their containing-instance kind and enclosing
semantic owner identify it, even when their static type is `System.Object`.
Apply that ownership to inherited calls, method groups, deferred functions and
state-machine capture guards; unrelated nested types' receivers retain their own
ownership. Independently check every
selected replacement: an originally static call must not acquire a consumer
receiver inside a deferred function or unsupported async/iterator execution.
Eager initial query sources remain eligible when their generated selectors do not
capture the consumer. A refusal marks every selected source call blocked and
returns no partial candidate, document changes, closure or resolution.

The introduction result identifies all original closure anchors and candidate
symbols, complete document diffs and the actual receiver resolution. Version 1
`MappingFingerprint` retains its mapping-only meaning; it is not advertised as a
hash of the full request. Full dependency/binding plan identity belongs to the
separately versioned explicit-binding extension.

Source and document paths establish exact Roslyn identity and unambiguous paths
within the acquired solution. They do not prove filesystem inode or symlink
uniqueness, or expand this no-write preparation contract into durable apply.

### Bounded explicit receiver reuse (2026-11-07)

When `ExistingReceiverFieldDocumentationId` is supplied, resolve that exact
instance field on the selected source class in the acquired original project
before new-field closure analysis and before empty-inventory success. Its
declared type must equal the mapping's exact receiver type. Inherited fields,
other owners, properties, static fields, unknown IDs and merely convertible
types refuse atomically; they never fall back to a new field. Preferred field
and parameter names are unused hints in this mode, including colliding hints.

Method-only reuse makes no constructor or caller edits and requires neither
caller bindings nor the new-field closure's constructor/type confinement proof.
Existing constructors, chains and caller wiring remain untouched. The original
selected-site admission and selected-rewrite deferred/state-machine guards still
apply. Every selected document must be authored and have an absolute exact
unique Roslyn path across the original solution's document contexts, including
linked/shared project contexts. Bypassing constructor closure does not bypass
that edit-path admission.

A selected constructor call has a separate deliberately narrow availability
proof: an ordinary unchained block constructor's first statement must assign
the selected field on this instance directly from an ordinary parameter of
exactly the field's type. Every selected constructor call must follow that
statement, with no competing writes or ref/out/ref-alias escape of the field
in that constructor. Conditional, nested or later assignment, a selected call
in the assignment RHS, helper execution before assignment and explicit
initializers/chaining refuse. This is not general dataflow or an
interprocedural availability proof. Explicit selection of only a safe method
may leave unsupported constructor source sites inventoried as skipped.

Reuse retains the original acquisition and inventory, shared invocation rewrite,
argument/target/receiver binding checks and final candidate verification. Its
closure contains only mapped calls at original anchors. Resolution reports
`ReusedExistingReceiver=true`, the exact field ID and actual name, and
`ParameterName=null`; no fields, parameters, assignments or caller arguments are
added. Refusal blocks every selected original site while preserving unselected
sites, and returns no candidate changes, closure, resolution or effects. A
freshly acquired valid candidate is a no-op, but even empty source inventory
must validate the explicit field. Version 1's mapping fingerprint remains
mapping-only. Receiver availability, lifetime, non-null and adapter behavior
remain explicit declared preconditions, separate from compiler structural proof.

## Consequences

Both planners remain internal and unwired from public hosts. The bounded case
introduces no framework registrations, guessed dependencies or writer effects.
Constructor chains during explicit existing-field reuse, version 2 explicit
parameter/dependency bindings, the characterized UTC property preset, and public
host admission remain separate delivery gates under issue 153. Later
multi-dependency planning must share one original closure; this bounded reuse
policy does not implement that extension.
Existing recipe consolidation and shared host exposure must pass admission
policy; MCP remains plan-only. This contract introduces no durable apply or
recovery mechanism.

The planners refuse some safe programs:

- A documentation-comment `cref` to the consumer or one of its constructors
  refuses as `introduction.type-use`, although it cannot construct the consumer.
- An explicitly typed `Consumer consumer = new Consumer(...)` local refuses as
  `introduction.type-use` and, because its creation is then not admitted, also as
  `introduction.consumer` and `introduction.caller-binding`.
- A selected call that is itself an argument of a consumer creation, such as
  `new Consumer(File.ReadAllText(path))` inside the consumer, refuses as
  `introduction.caller-binding`: the caller check requires unchanged arguments.
- `Expression.SymbolDocument(fileName)` refuses as `introduction.reflection`
  although it binds no member, because of its parameter's name.
- Late-bound members that share a name with a reflection member, and conditional
  text covered by the shared rules above, refuse even when they are harmless.

Hosts that later admit these planners should not parse blocker codes for
location. Blockers that belong to a selected call (`introduction.context` and
`introduction.atomic-refusal`) report its document and offset in `Path` and
`SpanStart`. Every other introduction blocker reports the selected project's file
and `0` there, and a located one embeds the absolute document path and offset in
its code (`introduction.<kind>:<path>:<offset>`).
